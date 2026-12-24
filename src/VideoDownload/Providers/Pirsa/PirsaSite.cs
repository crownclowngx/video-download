using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using VideoDownload.Infrastructure;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;

namespace VideoDownload.Providers.Pirsa;

public sealed class PirsaSite(ITransferBudget budget, MediaTools tools, HttpMessageHandler? handler = null)
    : ISite, IManifestFileSource, IDisposable
{
    private readonly FixedFileHttp http = new("PIRSA", budget, handler);
    public string Id => "pirsa";
    public string Name => "PIRSA";
    public bool SupportsParallelDownloads => true;
    public bool StableOutputs => true;
    public void Dispose() => http.Dispose();

    private sealed record Item(string Number, bool Video)
    {
        internal string Kind => Video ? "video" : "pdf";
        internal string Label => Video ? "视频" : "课件";
        internal string Extension => Video ? "mp4" : "pdf";
        internal string Key => $"v1:{Kind}:{Number}";
        internal string FileName => $"{Number}.{Extension}";
        internal string Source => Video ? $"https://pirsa.org/{Number}" : $"https://pdf.pirsa.org/files/{FileName}";

        internal bool ValidHeader(string? mime, ReadOnlyMemory<byte> prefix) => Video
            ? mime == "video/mp4" && prefix.Span.Slice(4, 4).SequenceEqual("ftyp"u8)
            : mime is ("application/pdf" or "application/octet-stream") && prefix.Span.StartsWith("%PDF-"u8);
    }

    private static Item? Parse(string input)
    {
        // 保留早期讲次的前导零。只接受公开入口，播放器地址不作为输入或历史来源。
        var match = Regex.Match(input, @"\A(?i:https?)://(?:(?i:pirsa\.org)/([0-9]{8})/?|(?i:pdf\.pirsa\.org)/files/([0-9]{8})\.pdf)(?:#[^\s\\]*)?\z",
            RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        return match.Groups[1].Success ? new(match.Groups[1].Value, true) : new(match.Groups[2].Value, false);
    }

    public bool Matches(string input) => Parse(input) != null;
    public Resource? DescribeFile(string input) => Parse(input) is { } item ? Describe(item) : null;
    private Resource Describe(Item item) =>
        new(Id, item.Key, item.Label, item.Extension, item.Number, "讲", item.Kind);
    public IEnumerable<string> ExtractInputs(string text) => WebInputs.Candidates(text).Select(x => x.Input).Where(Matches);

    private async Task<(string Title, string Url)> Playback(Item item, CancellationToken token)
    {
        var html = await http.Page(item.Source, token);
        using var page = await new HtmlParser().ParseDocumentAsync(html, token);
        var canonical = page.QuerySelector("link[rel=canonical]")?.GetAttribute("href");
        var sources = page.QuerySelectorAll("video-js#scitalk_video_js > source");
        if (canonical != item.Source || sources.Length != 1 || sources[0].GetAttribute("type") != "video/mp4"
            || sources[0].GetAttribute("src") is not { } url || url != $"https://interimhd.pirsa.org/{item.FileName}")
            throw new InvalidDataException("未找到与当前讲次匹配的 PIRSA 公开 MP4 播放源。");

        var title = page.Title?.Trim() ?? "";
        const string suffix = " | PIRSA";
        if (title.EndsWith(suffix, StringComparison.Ordinal)) title = title[..^suffix.Length].TrimEnd();
        return (title.Length > 0 ? title : "PIRSA " + item.Number, url);
    }

    public async Task<Catalog> Resolve(string input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var item = Parse(input) ?? throw new InvalidDataException("请使用 PIRSA 单讲或 PDF 课件链接。");
        var title = item.Video ? (await Playback(item, token)).Title : item.Number;
        var root = new Node(item.Key, title) { File = Describe(item) };
        return new(Id, title, item.Source, null, root, root.Id, [root.Id], [new("当前" + item.Label, root.Id)], []);
    }

    private Item Restore(ResourceRef file, Options options, string extension)
    {
        var key = Regex.Match(file.Key, @"\Av1:(video|pdf):([0-9]{8})\z");
        if (!key.Success || file.Site != Id)
            throw new InvalidDataException("PIRSA 资源标识无效。");
        var item = new Item(key.Groups[2].Value, key.Groups[1].Value == "video");
        if (options != new Options() || !item.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("PIRSA 仅支持保存原格式，请核对文件类型和后缀。");
        return item;
    }

    private async Task<long> Fetch(Item item, string? path, IProgress<Transfer>? progress, CancellationToken token)
    {
        var url = item.Video ? (await Playback(item, token)).Url : item.Source;
        return await http.Fetch(url, item.FileName, "下载" + item.Label, item.ValidHeader, path, progress, token);
    }

    public async Task<Availability> Inspect(Resource file, Options options, CancellationToken token)
    {
        var item = Restore(file.Reference, options, file.Extension);
        return new(Bytes: await Fetch(item, null, null, token), Extension: item.Extension);
    }

    public async Task Download(Output output, string work, bool allowRestart,
        IProgress<Transfer> progress, CancellationToken token)
    {
        var item = Restore(output.File, output.Options, Path.GetExtension(output.Path).TrimStart('.'));
        if (!allowRestart && File.Exists(output.Path) && new FileInfo(output.Path).Length > 0)
            throw new RestartRequired("PIRSA 暂不支持断点续传，需要从头下载当前文件。");

        var session = item.Video ? await tools.Ensure(progress, token) : null;
        var bytes = await Fetch(item, output.Path, progress, token);
        progress.Report(new("校验文件", bytes, bytes, Recovery.Restart) { Processing = true });
        if (session != null)
            await session.Validate(output.Path, output.Path, new(), 0, new(new("mp4", "mp4")), token);
        else
            await FixedFileValidation.Pdf(output.Path, token);
    }
}
