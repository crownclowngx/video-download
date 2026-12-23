using System.Text.RegularExpressions;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Media;

namespace VideoDownload.Providers.Vimeo;

// 在授权样本验证前不注册。非公开入口只在内存识别，不把访问材料转为公开 ID。
public sealed class VimeoSite(IMediaExtractor extractor, VimeoTransfer transport, MediaTools tools) : ISite
{
    public const string SiteId = "vimeo";
    public string Id => SiteId;
    public string Name => "Vimeo";
    private static readonly OutputProfile Profile = new("vod-avc-aac", Media: new([
        new(MediaMode.VideoAndAudio, Containers: [new("mp4","MP4","mp4")])
    ]));
    private static string Page(string id) => "https://vimeo.com/" + id;

    private static (string Id, bool Private)? Parse(string raw)
    {
        if (raw.Length > 4096 || raw.Contains('\\') || raw.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
            || !Uri.TryCreate(raw, UriKind.Absolute, out var uri) || !uri.IsDefaultPort || uri.UserInfo != ""
            || uri.Scheme != "https") return null;
        var pattern = uri.IdnHost switch
        {
            "vimeo.com" or "www.vimeo.com" => @"^/([1-9]\d{0,18})(/[^/]+)?/?$",
            "player.vimeo.com" => @"^/video/([1-9]\d{0,18})/?$",
            _ => null
        };
        if (pattern == null) return null;
        var match = Regex.Match(uri.AbsolutePath, pattern, RegexOptions.ECMAScript);
        return match.Success ? (match.Groups[1].Value, match.Groups[2].Success
            || uri.Query.Length != 0 || uri.Fragment.Length != 0) : null;
    }

    public bool Matches(string input) => Parse(input) != null;
    public IEnumerable<string> ExtractInputs(string text) =>
        Infrastructure.Network.WebInputs.Candidates(text).Select(c => c.Input).Where(Matches);

    private static string Key(ResourceRef file) => file.Site == SiteId
        && Regex.IsMatch(file.Key, @"\Av1:video:[1-9][0-9]{0,18}\z") ? file.Key[9..]
            : throw new InvalidDataException("原视频标识无效。");

    private async Task<PlaybackItem> Read(string id, CancellationToken ct)
    {
        PlaybackItem item;
        try
        {
            item = await extractor.Item(new("Vimeo", [Page(id), $"https://player.vimeo.com/video/{id}/"]),
                new(Page(id)), ct);
        }
        catch (ExtractionException e) when (e.Error == ExtractionError.Restricted)
        {
            throw new InvalidOperationException("Vimeo 访客无访问权限，当前入口尚未接入账号授权。");
        }
        if (item.Id != id || item.State is not ("not_live" or "was_live") || item.Duration is not (> 0 and < int.MaxValue))
            throw new InvalidDataException("无法验证该点播内容。");
        return item;
    }

    private static IEnumerable<PlaybackTrack> Eligible(PlaybackItem item) => item.Tracks.Where(t =>
        !t.Protected && t.Width > 0 && t.Height > 0 && t.Video.StartsWith("avc1.")
        && t.Protocol is "m3u8_native" or "m3u8" or "http_dash_segments"
        && VimeoTransfer.Allowed(t.ManifestAddress ?? t.Address)
        && (t.ManifestAddress ?? t.Address).AbsolutePath.EndsWith(t.Protocol == "http_dash_segments"
            ? ".mpd" : ".m3u8", StringComparison.OrdinalIgnoreCase)).OrderByDescending(t => Math.Min(t.Width!.Value, t.Height!.Value));

    private static InvalidDataException Invalid() => new("没有可验证的明文 HLS 或静态 DASH 点播，不能使用完整文件。");

    private async Task<Manifest> Choose(PlaybackItem item, Options options, CancellationToken ct)
    {
        if (options.Format != "" || options.Media is not { Mode: MediaMode.VideoAndAudio, Container: "mp4",
            Codec: "" or "h264", Audio: "" or "aac", QualityLimit: >= 0, AudioTrack: "", FrameRate: 0,
            Range: "", AudioBitrate: 0, EmbedChapters: false } spec)
            throw new InvalidDataException("所选规格不适用于此视频。");
        var track = Eligible(item).FirstOrDefault(t => spec.QualityLimit == 0 || Math.Min(t.Width!.Value,
            t.Height!.Value) <= spec.QualityLimit);
        if (track == null) throw Invalid();
        return await transport.Read(track, item.Duration!.Value, ct);
    }

    public async Task<Catalog> Resolve(string input, CancellationToken token)
    {
        var entry = Parse(input) ?? throw new InvalidDataException("无法识别此 Vimeo 链接。");
        if (entry.Private) throw new InvalidOperationException("含访问材料的链接尚不能安全重开，请使用获准保存的公开入口。");
        var item = await Read(entry.Id, token);
        if (!Eligible(item).Any()) throw Invalid();
        var root = new Node(entry.Id, item.Title) {
            File = new(Id, "v1:video:" + entry.Id, "视频", "mp4", entry.Id, "个视频", "video") { Profile = Profile }
        };
        return new(Id, item.Title, Page(entry.Id), null, root, root.Id, [root.Id], [new("当前视频", root.Id)], []);
    }

    public async Task<Availability> Inspect(Resource file, Options options, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            var item = await Read(Key(file.Reference), token);
            try
            {
                var manifest = await Choose(item, options, token);
                int quality = Math.Min(manifest.Width, manifest.Height);
                return new(Extension: "mp4", Media: new(Qualities: [new(quality, $"{quality}p")]));
            }
            catch (VimeoTransfer.Expired) when (attempt == 0) { token.ThrowIfCancellationRequested(); }
        }
    }

    public async Task Download(Output output, string work, bool allowRestart, IProgress<Transfer> progress,
        CancellationToken token)
    {
        var id = Key(output.File);
        var media = await tools.Ensure(progress, token);
        async Task<Manifest> ResolveManifest() => await Choose(await Read(id, token), output.Options, token);
        var (manifest, files) = await transport.Fetch(id, ResolveManifest, work, allowRestart, progress, token);
        progress.Report(new("封装点播", Recovery: Recovery.Step));
        await media.Mux(files, false, output.Path, output.Options.Media!, manifest.Seconds, token,
            new(new("mp4","mp4"), "h264","aac", manifest.Width, manifest.Height),
            new(Video: new(0), Audio: new(files.Length - 1)));
    }
}
