using System.Runtime.CompilerServices;
using System.Web;
using VideoDownload.Infrastructure;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;

namespace VideoDownload.Providers.YouTube;

public sealed partial class YouTubeSite(IMediaExtractor extractor, YouTubeTransfer transfer, MediaTools media,
    IOutputStorage storage, YouTubeAccount? account = null, bool playlists = false, bool acceptNew = true)
    : ISite, IManifestFileSource
{
    public const string SiteId = "youtube";
    public string Id => SiteId;
    public string Name => "YouTube";
    public bool SupportsParallelDownloads => true;
    public int? DefaultDownloadLimit => 2;
    public bool StableOutputs => true;
    internal static readonly ExtractionScope ItemScope = new("Youtube", [
        "https://www.youtube.com/watch", "https://www.youtube.com/youtubei/",
        "https://www.youtube.com/s/player/", "https://www.youtube.com/iframe_api",
        "https://www.youtube.com/tv", "https://manifest.googlevideo.com/api/manifest/"
    ]) { UseLocalSystemProxy = true, AllowScriptRuntime = true };
    // 仅使用候选解析器和公开样本，不传入账号或队列上下文。
    public static async Task CheckRelease(IMediaExtractor candidate, CancellationToken ct)
    {
        var item = await candidate.Item(ItemScope, new("https://www.youtube.com/watch?v=DTi8wZ1a1TA"), ct);
        if (item.Id != "DTi8wZ1a1TA" || item.State != "not_live"
            || !item.Tracks.Any(t => !t.Protected && t.Protocol == "https"
                && t.Video.StartsWith("avc1.") && t.Audio == "none")
            || !item.Tracks.Any(t => !t.Protected && t.Protocol == "https"
                && t.Audio == "mp4a.40.2" && t.Video == "none"))
            throw new InvalidDataException("公开元数据回归未通过。");
    }

    private static readonly OutputProfile Profile = new("avc-aac", Media: new([
        new(MediaMode.VideoAndAudio, Containers: [new("mp4", "MP4", "mp4")])
    ]) { QualityLimits = [new(1080, "上限 1080p"), new(720, "上限 720p"), new(480, "上限 480p"),
        new(360, "上限 360p"), new(240, "上限 240p"), new(144, "上限 144p")] });

    // 公开单条首次显示样本时消费一次解析所得的规格摘要。不会缓存媒体地址，也不跨会话复用。
    private readonly ConditionalWeakTable<Resource, FirstSample> samples = new();
    private sealed record FirstSample(MediaAvailability Choices, long Bytes, long Created);

    private static bool ValidId(string? value) => value is { Length: 11 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static string Watch(string id) => "https://www.youtube.com/watch?v=" + id;

    private static string? Parse(string input)
    {
        if (input.Length > 4096 || input.Contains('\\') || input.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            || !Uri.TryCreate(input, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")
            || u.UserInfo != "" || !u.IsDefaultPort)
            return null;
        var path = u.AbsolutePath.TrimEnd('/');
        var id = u.IdnHost switch
        {
            "youtu.be" when path.Length > 1 => path[1..],
            "youtube.com" or "www.youtube.com" or "m.youtube.com" => path switch
            {
                "/watch" => HttpUtility.ParseQueryString(u.Query)["v"],
                _ when path.StartsWith("/shorts/", StringComparison.Ordinal) => path[8..],
                _ => null
            },
            _ => null
        };
        return ValidId(id) ? id : null;
    }

    public bool Matches(string input) => acceptNew && (Parse(input) != null || playlists && ListEntry.Parse(input) != null);
    public IEnumerable<string> ExtractInputs(string text) =>
        WebInputs.Candidates(text).Select(c => c.Input).Where(Matches);

    private static Resource Video(string id) =>
        new(SiteId, "v1:video:" + id, "视频", "mp4", id, "个视频", "video") { Profile = Profile };

    private static Resource ListedVideo(string id) =>
        Video(id) with { DeferSample = true, InspectOnDownload = true };

    public Resource? DescribeFile(string input) =>
        acceptNew && ListEntry.Parse(input) == null && Parse(input) is { } id ? ListedVideo(id) : null;

    internal static bool IsPlaylist(string input) => ListEntry.Parse(input) is { Current: null };

    private static string IdOf(ResourceRef file) =>
        file.Site == SiteId && file.Key.StartsWith("v1:video:", StringComparison.Ordinal) && ValidId(file.Key[9..])
            ? file.Key[9..] : throw new InvalidDataException("无法识别原视频，请重新解析链接。");

    private readonly SemaphoreSlim playback = new(1, 1);
    private sealed record Pause(string Message, bool RequiresConfirmation);
    private volatile Pause? lastPause;

    // 排队和退避中的请求属于启动时的同一轮。收到站点限制后整轮停止，手动继续才启动新一轮。
    private async Task<Tracks> Read(string id, Pause? previous, LoginOperation operation, CancellationToken ct)
    {
        await playback.WaitAsync(ct);
        try
        {
            if (lastPause is { } paused && !ReferenceEquals(previous, paused))
                throw new SitePauseRequired(paused.Message, paused.RequiresConfirmation);
            return await ReadOnce(id, operation, ct);
        }
        catch (SitePauseRequired e)
        {
            if (ReferenceEquals(previous, lastPause)) lastPause = new(e.Message, e.RequiresConfirmation);
            throw;
        }
        catch (Exception e) when (e is ExtractionException { Error: ExtractionError.Challenge
            or ExtractionError.Unverified or ExtractionError.RateLimited }
            or HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests })
        {
            var pause = e switch
            {
                ExtractionException { Error: ExtractionError.Challenge } =>
                    new Pause("YouTube 要求人机验证，请从设置打开专用浏览器确认账号后手动继续。", true),
                ExtractionException { Error: ExtractionError.Unverified } => new Pause(e.Message, true),
                _ => new Pause("YouTube 限制了请求频率，请稍后手动继续。", false)
            };
            lastPause = pause;
            throw new SitePauseRequired(pause.Message, pause.RequiresConfirmation);
        }
        finally { playback.Release(); }
    }

    private async Task<Tracks> ReadOnce(string id, LoginOperation operation, CancellationToken ct)
    {
        var page = new Uri(Watch(id));
        Task<PlaybackItem> Guest() => extractor.Item(ItemScope, page, ct);
        var item = account == null ? await Guest() : await account.Request(operation, Guest, s => s.Item(page, ct), ct);
        ct.ThrowIfCancellationRequested();
        return Tracks.From(id, item);
    }

    public async Task<Catalog> Resolve(string input, CancellationToken token)
    {
        if (playlists && ListEntry.Parse(input) is { } list)
            return await Playlist(list, token);
        var id = Parse(input) ?? throw new InvalidDataException("请提供有效的 YouTube 单条视频链接。");
        var tracks = await Read(id, lastPause, LoginOperation.Resolve, token);
        var file = Video(id);
        if (account?.Account == null && tracks.Select(Profile.Defaults) is { } best)
            samples.Add(file, new(tracks.Choices, best.Bytes, Stopwatch.GetTimestamp()));
        var node = new Node(id, tracks.Title) { File = file };
        return new(Id, node.Title, Watch(id), null, node, id, [id], [new("当前视频", id)], []);
    }

    public async Task<Availability> Inspect(Resource file, Options options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (account?.Account == null && samples.TryGetValue(file, out var sample) && samples.Remove(file)
            && options == Profile.Defaults && Stopwatch.GetElapsedTime(sample.Created) < TimeSpan.FromSeconds(30))
            return new(Bytes: sample.Bytes, Extension: "mp4", Estimated: true, TemporaryBytes: sample.Bytes,
                Media: sample.Choices);
        Tracks tracks;
        try { tracks = await Read(IdOf(file.Reference), lastPause, LoginOperation.Inspect, token); }
        catch (YouTubeDenied e) { return new(Access.Denied, e.Message); }
        catch (UnauthorizedAccessException) { return new(Access.Denied, "当前账号无权访问此内容。"); }
        catch (InvalidDataException e) { return new(Access.Denied, e.Message); }
        if (tracks.Select(options) is not { } pair)
            return new(Access.Denied, Specification, Media: tracks.Choices);
        return new(Bytes: pair.Bytes, Extension: "mp4", Estimated: true, TemporaryBytes: pair.Bytes,
            Media: tracks.Choices);
    }

    private const string Specification = "没有符合所选规格的独立视频与音频，请调整画质上限或重新选择 MP4。";

    public async Task Download(Output output, string work, bool allowRestart, IProgress<Transfer> progress,
        CancellationToken token)
    {
        var id = IdOf(output.File);
        if (!new MediaContainer("mp4", "mp4").MatchesPath(output.Path))
            throw new InvalidDataException("请重新确认 MP4 成品路径。");

        var previous = lastPause;
        async Task<Pair> ResolvePair(string? version, long verified = 0, long? total = null)
        {
            for (int attempt = 0; ; attempt++)
            {
                progress.Report(new(attempt == 0 ? "正在解析播放地址" : $"正在重试解析（{attempt}/2）",
                    verified, total, Recovery.Bytes));
                try
                {
                    return (await Read(id, previous, LoginOperation.Download, token)).Select(output.Options, version)
                        ?? throw new InvalidDataException(Specification);
                }
                catch (Exception e) when (attempt < 2 && !token.IsCancellationRequested &&
                    e is ExtractionException { Error: ExtractionError.Timeout or ExtractionError.Network }
                        or HttpRequestException { StatusCode: null or >= System.Net.HttpStatusCode.InternalServerError }
                        or OperationCanceledException { InnerException: TimeoutException })
                {
                    await Task.Delay(TimeSpan.FromSeconds(2 << attempt), token);
                }
            }
        }
        var saved = allowRestart ? null : await YouTubeTransfer.SavedVersion(work, token);
        var pair = await ResolvePair(saved);
        storage.CheckDirectory(work, pair.Bytes > long.MaxValue / 2 ? long.MaxValue : pair.Bytes * 2);
        var tools = await media.Ensure(progress, token);
        string[] inputs;
        try
        {
            inputs = await transfer.Fetch(work, pair, bytes => ResolvePair(pair.Version, bytes, pair.Bytes),
                allowRestart, progress, token);
        }
        catch (SitePauseRequired e)
        {
            lastPause = new(e.Message, e.RequiresConfirmation);
            throw;
        }
        progress.Report(new("核对独立音视频轨", pair.Bytes, pair.Bytes, Recovery.Step));
        // 防止误标的合轨整片被映射成单轨。工具只接收本地 ISO BMFF 输入。
        foreach (var input in inputs)
        {
            await using var file = File.OpenRead(input);
            var header = new byte[12];
            if (file.Length < header.Length) throw new InvalidDataException("播放轨文件不完整。");
            await file.ReadExactlyAsync(header, token);
            if (!header.AsSpan(4, 4).SequenceEqual("ftyp"u8))
                throw new InvalidDataException("播放轨不是预期的 MP4 媒体。");
        }
        var expected = new MediaExpectation(new("mp4", "mp4"), "h264", "aac",
            pair.Video.Source.Width!.Value, pair.Video.Source.Height!.Value);
        await tools.Validate(inputs[0], inputs[0], new(MediaMode.Video), pair.Seconds,
            expected with { AudioCodec = "" }, token);
        await tools.Validate(inputs[1], inputs[1], new(MediaMode.Audio), pair.Seconds,
            new(new("m4a", "mp4"), AudioCodec: "aac"), token);
        progress.Report(new("封装 MP4", pair.Bytes, pair.Bytes, Recovery.Step));
        await tools.Mux(inputs, false, output.Path, output.Options.Media!, pair.Seconds, token, expected,
            new(Video: new(0), Audio: new(1)),
            verifying: () => progress.Report(new("校验成品", pair.Bytes, pair.Bytes, Recovery.Step)));
    }
}
