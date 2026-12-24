using System.IO.Compression;
using System.Text.RegularExpressions;
using VideoDownload.Infrastructure;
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

    internal static BimsaItem? Parse(Uri uri)
    {
        if (uri.AbsolutePath is "/bimsavideo.html" or "/class/postVideo.php")
        {
            var video = Regex.Match(uri.Query, @"^\?id=" + Number + @"(?:\.mp4)?$", RegexOptions.IgnoreCase);
            return video.Success ? new(video.Groups[1].Value, "mp4") : null;
        }
        // 官网对同一份公开课件附加随机 id，不能将它用作资源身份或重试地址。
        var note = Regex.Match(uri.AbsolutePath, "^/doc/notes/" + Note + "$");
        return note.Success && Regex.IsMatch(uri.Query, @"^(?:\?id=[0-9]+(?:\.[0-9]+)?)?$")
            ? new(note.Groups[1].Value, note.Groups[2].Value) : null;
    }

    internal static BimsaItem? FromFile(string name, bool video)
    {
        var match = Regex.Match(name, video ? @"\A" + Number + @"\.mp4\z" : @"\A" + Note + @"\z",
            video ? RegexOptions.IgnoreCase : RegexOptions.None);
        return match.Success ? new(match.Groups[1].Value, video ? "mp4" : match.Groups[2].Value) : null;
    }

    internal Resource Resource(string site) =>
        new(site, Key, Video ? "视频" : "课件", Extension, Id, "讲", Video ? "video" : "note");

    internal static BimsaItem Restore(string key)
    {
        var video = Regex.Match(key, @"\Av1:video:" + Number + @"\z");
        if (video.Success) return new(video.Groups[1].Value, "mp4");
        var note = Regex.Match(key, @"\Av1:note:" + Note + @"\z");
        if (note.Success) return new(note.Groups[1].Value, note.Groups[2].Value);
        throw new InvalidDataException("BIMSA 资源标识无效。");
    }
}

public sealed class BimsaSite(BimsaClient client, MediaTools tools) : ISite, IManifestFileSource
{
    public string Id => "bimsa";
    public string Name => "BIMSA";
    public bool SupportsParallelDownloads => true;
    public bool StableOutputs => true;

    private static Uri? Address(string input) =>
        input.Length <= 4096 && !input.Contains('\\') && !input.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
        && Uri.TryCreate(input, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
        && uri.IsDefaultPort && uri.UserInfo == "" && uri.IdnHost is "bimsa.net" or "www.bimsa.net" ? uri : null;

    internal static bool IsActivity(string input) => Address(input) is { } uri && BimsaActivity.Folder(uri) != null;

    public bool Matches(string input) => Address(input) is { } uri
        && (BimsaActivity.Folder(uri) != null || BimsaItem.Parse(uri) != null);
    public Resource? DescribeFile(string input) =>
        Address(input) is { } uri ? BimsaItem.Parse(uri)?.Resource(Id) : null;
    public IEnumerable<string> ExtractInputs(string text) =>
        WebInputs.Candidates(text).Select(c => c.Input).Where(Matches);

    public async Task<Catalog> Resolve(string input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var uri = Address(input) ?? throw new InvalidDataException("请使用 BIMSA 官网链接。");
        if (BimsaActivity.Folder(uri) is { } folder)
            return (await client.Activity(folder, token)).Catalog(Id);
        var item = BimsaItem.Parse(uri) ?? throw new InvalidDataException("请使用 BIMSA 活动、单视频或公开课件链接。");
        var (title, activity) = item.Video ? await client.Lecture(item, token) : (item.Id, "");
        var type = item.Video ? "视频" : "课件";
        var root = new Node(item.Key, title)
        {
            File = item.Resource(Id)
        };
        List<Scope> scopes = [new("当前" + type, root.Id)];
        if (BimsaActivity.ValidFolder(activity))
        {
            // 播放器提供的活动目录须反向核对讲次。活动页不可用时仍可独立保存已核对的视频。
            try
            {
                var page = await client.Activity(activity, token);
                if (page.Contains(item))
                {
                    var overview = page.Overview(Id);
                    root.Children.Add(overview);
                    scopes.Add(new("综合", overview.Id));
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is
                HttpRequestException or IOException or InvalidDataException or InvalidOperationException or OperationCanceledException)
            {
                root.Note = "活动页暂不可用，仅提供当前视频。";
            }
        }
        return new(Id, title, item.Source, null, root, root.Id, [root.Id], [.. scopes], []);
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
        if (file.Key.StartsWith(BimsaActivity.Prefix, StringComparison.Ordinal))
        {
            var overview = await Overview(file.Reference, options, file.Extension, token);
            return new(Bytes: System.Text.Encoding.UTF8.GetByteCount(overview), Extension: "md");
        }
        var item = Restore(file.Reference, options, file.Extension);
        var bytes = await client.Fetch(item, null, null, token);
        return new(Bytes: bytes, Extension: item.Extension);
    }

    private async Task<string> Overview(ResourceRef file, Options options, string extension, CancellationToken token)
    {
        if (file.Site != Id || options != new Options() || !extension.Equals("md", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("BIMSA 综合资料仅支持 Markdown。");
        var page = await client.Activity(BimsaActivity.RestoreFolder(file.Key), token);
        if (page.Key != file.Key)
            throw new InvalidDataException("BIMSA 活动内容已更新，请重新解析后确认综合资料。");
        return page.Markdown;
    }

    public async Task<FilePreview?> Preview(Resource file, Options options, CancellationToken token) =>
        file.Key.StartsWith(BimsaActivity.Prefix, StringComparison.Ordinal)
            ? new(Text: await Overview(file.Reference, options, file.Extension, token)) : null;

    public async Task Download(Output output, string work, bool allowRestart,
        IProgress<Transfer> progress, CancellationToken token)
    {
        var extension = Path.GetExtension(output.Path).TrimStart('.');
        if (output.File.Key.StartsWith(BimsaActivity.Prefix, StringComparison.Ordinal))
        {
            progress.Report(new("生成综合资料") { Processing = true });
            var overview = await Overview(output.File, output.Options, extension, token);
            await File.WriteAllTextAsync(output.Path, overview, token);
            return;
        }
        var item = Restore(output.File, output.Options, extension);
        if (!allowRestart && File.Exists(output.Path) && new FileInfo(output.Path).Length > 0)
            throw new RestartRequired("BIMSA 暂不支持断点续传，需要从头下载当前文件。");

        var session = item.Video ? await tools.Ensure(progress, token) : null;
        var bytes = await client.Fetch(item, output.Path, progress, token);
        progress.Report(new("校验文件", bytes, bytes, Recovery.Restart) { Processing = true });
        if (session != null)
            await session.Validate(output.Path, output.Path, new(), 0, new(new("mp4", "mp4")), token);
        else if (item.Extension == "pdf")
            await FixedFileValidation.Pdf(output.Path, token);
        else
            ValidateSlides(output.Path);
    }

    private static void ValidateSlides(string path)
    {
        using var slides = ZipFile.OpenRead(path);
        if (slides.GetEntry("[Content_Types].xml") is not { Length: > 0 }
            || slides.GetEntry("ppt/presentation.xml") is not { Length: > 0 })
            throw new InvalidDataException("BIMSA 课件缺少 PPTX 文档结构。");
    }
}
