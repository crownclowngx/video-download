using System.Text;
using System.Text.RegularExpressions;
using VideoDownload.Infrastructure;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Media;

namespace VideoDownload.Providers.Vimeo;

public interface IVimeoPlayer
{
    Task<string> Read(string id, CancellationToken token);
}

// 入口只接受可重建的单条编号。播放器与实验性提取器由组装方二选一，失败不切换。
public sealed class VimeoSite : ISite, IManifestFileSource
{
    private readonly VimeoTransfer transport;
    private readonly MediaTools tools;
    private readonly IOutputStorage storage;
    private readonly Func<string, CancellationToken, Task<Video>> read;
    private sealed record Video(string Title, double Seconds, Uri? Master, PlaybackTrack[] Tracks);

    public VimeoSite(IVimeoPlayer player, VimeoTransfer transport, MediaTools tools, IOutputStorage storage)
    {
        this.transport = transport;
        this.tools = tools;
        this.storage = storage;
        read = async (id, ct) =>
        {
            var (title, master, seconds) = Hls(await player.Read(id, ct), id);
            return new(title, seconds, master, []);
        };
    }

    public VimeoSite(IMediaExtractor extractor, VimeoTransfer transport, MediaTools tools, IOutputStorage storage)
    {
        this.transport = transport;
        this.tools = tools;
        this.storage = storage;
        read = (id, ct) => Extract(extractor, id, ct);
    }

    public const string SiteId = "vimeo";
    public string Id => SiteId;
    public string Name => "Vimeo";
    public bool SupportsParallelDownloads => true;
    public int? DefaultDownloadLimit => 2;
    private static readonly OutputProfile Profile = VimeoVod.Profile("vod-avc-aac");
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
        // 不把含访问片段的路径经 Uri 归一化（如 /123/hash/..）后当作公开入口。
        int start = raw.IndexOf('/', Uri.UriSchemeHttps.Length + 3);
        if (start < 0 || !raw.AsSpan(start).SequenceEqual(uri.AbsolutePath + uri.Query + uri.Fragment))
            return null;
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

    private static Resource File(string id, bool defer = true) =>
        new(SiteId, "v1:video:" + id, "视频", "mp4", id, "个视频", "video")
        { Profile = Profile, DeferSample = defer, InspectOnDownload = defer };

    public Resource? DescribeFile(string input) => Parse(input) is { Private: false } entry ? File(entry.Id) : null;

    internal static (string Title, Uri Master, double Seconds) Hls(string html, string id)
    {
        try
        {
            var match = Regex.Match(html, @"\bwindow\.playerConfig\s*=\s*(?=\{)");
            if (!match.Success) throw InvalidPlayer();
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(html[(match.Index + match.Length)..]));
            using var config = JsonDocument.ParseValue(ref reader);
            var video = config.RootElement.GetProperty("video");
            var duration = video.GetProperty("duration").GetDouble();
            if (video.GetProperty("id").ToString() != id || duration is not (> 0 and < int.MaxValue)
                || video.TryGetProperty("live_event", out var live) && live.ValueKind != JsonValueKind.Null
                || video.TryGetProperty("drm", out var drm) && drm.ValueKind is not (JsonValueKind.False or JsonValueKind.Null))
                throw InvalidPlayer();
            var files = config.RootElement.GetProperty("request").GetProperty("files");
            var hls = files.GetProperty("hls");
            var cdn = hls.GetProperty("cdns").GetProperty(hls.GetProperty("default_cdn").GetString()!);
            if (!Uri.TryCreate(cdn.GetProperty("avc_url").GetString(), UriKind.Absolute, out var master)
                || !VimeoTransfer.Allowed(master) || !master.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                throw InvalidPlayer();
            var title = video.TryGetProperty("title", out var name) ? name.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(title) || title.Contains("://") || title.Contains("?h=")) title = "Vimeo " + id;
            return (title, master, duration);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or InvalidOperationException
            or ArgumentException)
        {
            throw InvalidPlayer();
        }
    }

    private static InvalidDataException InvalidPlayer() =>
        new("无法验证对应的 Vimeo 明文 HLS 点播，请核对视频及播放权限。");

    private static async Task<Video> Extract(IMediaExtractor extractor, string id, CancellationToken ct)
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
        var tracks = Eligible(item).ToArray();
        if (tracks.Length == 0) throw Invalid();
        return new(item.Title, item.Duration.Value, null, tracks);
    }

    private static IEnumerable<PlaybackTrack> Eligible(PlaybackItem item) => item.Tracks.Where(t =>
        !t.Protected && t.Width > 0 && t.Height > 0 && t.Video.StartsWith("avc1.")
        && t.Protocol is "m3u8_native" or "m3u8" or "http_dash_segments"
        && VimeoTransfer.Allowed(t.ManifestAddress ?? t.Address)
        && (t.ManifestAddress ?? t.Address).AbsolutePath.EndsWith(t.Protocol == "http_dash_segments"
            ? ".mpd" : ".m3u8", StringComparison.OrdinalIgnoreCase)).OrderByDescending(t => Math.Min(t.Width!.Value, t.Height!.Value));

    private static InvalidDataException Invalid() => new("没有可验证的明文 HLS 或静态 DASH 点播，不能使用完整文件。");

    // 同时只打开一个播放器。限制发生前已排在门外的请求也停止，分段传输不占解析位置。
    private readonly SemaphoreSlim playback = new(1, 1);
    private sealed record Pause(string Message, bool RequiresConfirmation);
    private volatile Pause? lastPause;

    private async Task<T> Serialize<T>(Func<Task<T>> resolve, Pause? previous, CancellationToken token)
    {
        await playback.WaitAsync(token);
        try
        {
            if (lastPause is { } paused && !ReferenceEquals(paused, previous))
                throw new SitePauseRequired(paused.Message, paused.RequiresConfirmation);
            return await resolve();
        }
        catch (SitePauseRequired e)
        {
            if (ReferenceEquals(lastPause, previous)) lastPause = new(e.Message, e.RequiresConfirmation);
            throw;
        }
        finally { playback.Release(); }
    }

    private async Task<Manifest> Choose(string id, Options options, CancellationToken ct)
    {
        if (options.Format != "" || options.Media is not { Mode: MediaMode.VideoAndAudio, Container: "mp4",
            Codec: "" or "h264", Audio: "" or "aac", QualityLimit: >= 0, AudioTrack: "", FrameRate: 0,
            Range: "", AudioBitrate: 0, EmbedChapters: false } spec)
            throw new InvalidDataException("所选规格不适用于此视频。");
        var item = await read(id, ct);
        if (item.Master != null) return await transport.ReadHls(item.Master, item.Seconds, spec.QualityLimit, ct);
        var track = item.Tracks.FirstOrDefault(t => spec.QualityLimit == 0 || Math.Min(t.Width!.Value,
            t.Height!.Value) <= spec.QualityLimit);
        if (track == null) throw Invalid();
        return await transport.Read(track, item.Seconds, ct);
    }

    public async Task<Catalog> Resolve(string input, CancellationToken token)
    {
        var entry = Parse(input) ?? throw new InvalidDataException("无法识别此 Vimeo 链接。");
        if (entry.Private) throw new InvalidOperationException("含访问材料的链接尚不能安全重开，请使用获准保存的公开入口。");
        var item = await Serialize(() => read(entry.Id, token), lastPause, token);
        var root = new Node(entry.Id, item.Title) { File = File(entry.Id, defer: item.Master != null) };
        return new(Id, item.Title, Page(entry.Id), null, root, root.Id, [root.Id], [new("当前视频", root.Id)], []);
    }

    public async Task<Availability> Inspect(Resource file, Options options, CancellationToken token)
    {
        var previous = lastPause;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var manifest = await Serialize(() => Choose(Key(file.Reference), options, token), previous, token);
                int quality = Math.Min(manifest.Width, manifest.Height);
                return new(Extension: "mp4", Media: new(Qualities: [new(quality, $"{quality}p")]));
            }
            catch (VimeoTransfer.Expired) when (attempt == 0) { token.ThrowIfCancellationRequested(); }
        }
    }

    public Task Download(Output output, string work, bool allowRestart, IProgress<Transfer> progress,
        CancellationToken token)
    {
        var id = Key(output.File);
        var previous = lastPause;
        Task<Manifest> ResolveManifest() => Serialize(() => Choose(id, output.Options, token), previous, token);
        return VimeoVod.Download(id, ResolveManifest, transport, tools, storage, output, work, allowRestart, progress, token);
    }
}
