using System.IO.Compression;
using System.Text.RegularExpressions;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;

namespace VideoDownload.Providers.Bimsa;

internal sealed record BimsaItem(string Id, string Extension)
{
    internal bool Video => Extension == "mp4";
    internal string FileName => $"{Id}.{Extension}";
    internal string Key => Video ? "v1:video:" + Id : "v1:note:" + FileName;
    internal string Source => Video ? $"https://bimsa.net/bimsavideo.html?id={FileName}"
        : $"https://bimsa.net/doc/notes/{FileName}";

    private const string Number = @"([1-9][0-9]{0,18})";
    private const string Note = Number + @"\.(pdf|pptx)";

    internal static BimsaItem? Parse(string input)
    {
        if (input.Length > 4096 || input.Contains('\\') || input.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
            || !Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")
            || !uri.IsDefaultPort || uri.UserInfo != "" || uri.IdnHost is not ("bimsa.net" or "www.bimsa.net"))
            return null;

        if (uri.AbsolutePath is "/bimsavideo.html" or "/class/postVideo.php")
        {
            var video = Regex.Match(uri.Query, @"^\?id=" + Number + @"(?:\.mp4)?$");
            return video.Success ? new(video.Groups[1].Value, "mp4") : null;
        }
        // 官网对同一份公开课件附加随机 id，不能将它用作资源身份或重试地址。
        var note = Regex.Match(uri.AbsolutePath, "^/doc/notes/" + Note + "$");
        return note.Success && Regex.IsMatch(uri.Query, @"^(?:\?id=[0-9]+(?:\.[0-9]+)?)?$")
            ? new(note.Groups[1].Value, note.Groups[2].Value) : null;
    }

    internal static BimsaItem Restore(string key)
    {
        var video = Regex.Match(key, @"\Av1:video:" + Number + @"\z");
        if (video.Success) return new(video.Groups[1].Value, "mp4");
        var note = Regex.Match(key, @"\Av1:note:" + Note + @"\z");
        if (note.Success) return new(note.Groups[1].Value, note.Groups[2].Value);
        throw new InvalidDataException("BIMSA 资源标识无效。");
    }
}

public sealed class BimsaSite(BimsaClient client, MediaTools tools) : ISite
{
    public string Id => "bimsa";
    public string Name => "BIMSA";
    public bool StableOutputs => true;

    public bool Matches(string input) => BimsaItem.Parse(input) != null;
    public IEnumerable<string> ExtractInputs(string text) =>
        WebInputs.Candidates(text).Select(c => c.Input).Where(Matches);

    public async Task<Catalog> Resolve(string input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var item = BimsaItem.Parse(input) ?? throw new InvalidDataException("请使用 BIMSA 单视频或公开课件链接。");
        var title = item.Video ? await client.Title(item, token) : item.Id;
        var type = item.Video ? "视频" : "课件";
        var root = new Node(item.Key, title)
        {
            File = new(Id, item.Key, type, item.Extension, item.Id, "讲", item.Video ? "video" : "note")
        };
        return new(Id, title, item.Source, null, root, root.Id, [root.Id], [new("当前" + type, root.Id)], []);
    }

    private BimsaItem Restore(ResourceRef file, Options options, string extension)
    {
        var item = BimsaItem.Restore(file.Key);
        if (file.Site != Id || options != new Options()
            || !string.Equals(extension, item.Extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("BIMSA 仅支持保存原格式，请核对文件类型和后缀。");
        return item;
    }

    public async Task<Availability> Inspect(Resource file, Options options, CancellationToken token)
    {
        var item = Restore(file.Reference, options, file.Extension);
        var bytes = await client.Fetch(item, null, null, token);
        return new(Bytes: bytes, Extension: item.Extension);
    }

    public async Task Download(Output output, string work, bool allowRestart,
        IProgress<Transfer> progress, CancellationToken token)
    {
        var item = Restore(output.File, output.Options, Path.GetExtension(output.Path).TrimStart('.'));
        if (!allowRestart && File.Exists(output.Path) && new FileInfo(output.Path).Length > 0)
            throw new RestartRequired("BIMSA 暂不支持断点续传，需要从头下载当前文件。");

        var session = item.Video ? await tools.Ensure(progress, token) : null;
        var bytes = await client.Fetch(item, output.Path, progress, token);
        progress.Report(new("校验文件", bytes, bytes, Recovery.Restart));
        if (session != null)
            await session.Validate(output.Path, output.Path, new(), 0, new(new("mp4", "mp4")), token);
        else
            await ValidateNote(output.Path, item.Extension, token);
    }

    private static async Task ValidateNote(string path, string extension, CancellationToken token)
    {
        if (extension == "pdf")
        {
            await using var file = File.OpenRead(path);
            var tail = new byte[Math.Min(1024, file.Length)];
            file.Seek(-tail.Length, SeekOrigin.End);
            await file.ReadExactlyAsync(tail, token);
            if (tail.AsSpan().IndexOf("%%EOF"u8) < 0)
                throw new InvalidDataException("BIMSA PDF 缺少结束标记。");
            return;
        }

        using var slides = ZipFile.OpenRead(path);
        if (slides.GetEntry("[Content_Types].xml") is not { Length: > 0 }
            || slides.GetEntry("ppt/presentation.xml") is not { Length: > 0 })
            throw new InvalidDataException("BIMSA 课件缺少 PPTX 文档结构。");
    }
}
