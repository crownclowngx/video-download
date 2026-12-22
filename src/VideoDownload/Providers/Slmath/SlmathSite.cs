using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using VideoDownload.Infrastructure;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Providers.Vimeo;

namespace VideoDownload.Providers.Slmath;

// 清单的片段只标识讲次中的录像。播放器地址及其访问参数每次从官网重取。
public sealed class SlmathSite(ITransferBudget budget, MediaTools tools, HttpMessageHandler? pages = null,
    HttpMessageHandler? media = null) : ISite, IManifestFileSource, IDisposable
{
    private const string Home = "https://www.slmath.org/";
    private readonly HttpClient http = new(pages ?? Handler(Home));
    private readonly HttpClient player = pages == null
        ? new(Handler("https://player.vimeo.com/")) : new(pages, disposeHandler: false);
    private readonly VimeoTransfer transfer = new(budget, media ?? Handler("https://vod-adaptive-ak.vimeocdn.com/"));
    private static HttpMessageHandler Handler(string origin) => LocalProxy.For(new(origin)) is { } proxy
        ? new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false,
            Proxy = new WebProxy(proxy), ConnectTimeout = TimeSpan.FromSeconds(12), MaxResponseDrainSize = 0 }
        : new PublicMediaHandler();

    public string Id => "slmath";
    public string Name => "SLMath";
    public void Dispose()
    {
        player.Dispose();
        http.Dispose();
        transfer.Dispose();
    }

    private static readonly OutputProfile Profile = new("slmath-avc-aac", Media: new([
        new(MediaMode.VideoAndAudio, Containers: [new("mp4", "MP4", "mp4")])
    ]));

    private sealed record Lecture(string Kind, string Event, string Schedule, string Video)
    {
        public string Key => $"{Kind}/{Event}/schedules/{Schedule}#vimeo-{Video}";
    }

    private static Lecture? Parse(string input)
    {
        if (input.Length > 180) return null;
        var m = Regex.Match(input, @"\Ahttps://www\.slmath\.org/(workshops|summer-schools|seminars|msri-up)/([1-9][0-9]{0,9})/schedules/([1-9][0-9]{0,9})#vimeo-([1-9][0-9]{0,17})\z");
        return m.Success ? new(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value) : null;
    }

    public bool Matches(string input) => Parse(input) != null;
    public IEnumerable<string> ExtractInputs(string text) => WebInputs.Candidates(text).Select(x => x.Input).Where(Matches);
    public Resource? DescribeFile(string input) => Parse(input) is { } item
        ? new(Id, item.Key, "视频", "mp4", item.Video, "段录像", "video") { Profile = Profile } : null;

    private async Task<string> Page(HttpClient client, Uri uri, int maximum, CancellationToken ct)
    {
        using var slot = await budget.Acquire(uri.IdnHost, ct, TransferPurpose.Metadata);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("Shiliu/1.0");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new InvalidOperationException("SLMath 或 Vimeo 拒绝访客访问此录像。");
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > maximum)
            throw new InvalidDataException("无法读取课程或播放器。");
        using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var data = new MemoryStream();
        var buffer = new byte[32768];
        while (true)
        {
            int n = await stream.ReadAsync(buffer, timeout.Token);
            if (n == 0) break;
            await budget.Wait(n, ct);
            if (data.Length + n > maximum) throw new InvalidDataException("课程响应过大。");
            data.Write(buffer, 0, n);
        }
        return Encoding.UTF8.GetString(data.GetBuffer(), 0, (int)data.Length);
    }

    private static IEnumerable<(JsonElement Row, JsonElement Video)> Videos(JsonElement data)
    {
        if (data.TryGetProperty("workshop_videos", out var workshops))
        {
            foreach (var video in workshops.EnumerateArray())
                yield return (video.GetProperty("ws_schedule"), video.GetProperty("video_file"));
        }
        else if (data.TryGetProperty("summer_school_schedules", out var schools))
        {
            foreach (var block in schools.EnumerateArray())
            foreach (var day in block.GetProperty("grouped_schedules").EnumerateArray())
            foreach (var row in day.GetProperty("schedules").EnumerateArray())
            foreach (var video in row.GetProperty("videos").EnumerateArray())
                yield return (row, video.GetProperty("playable"));
        }
        else
        {
            foreach (var row in data.GetProperty("workshop_schedules").EnumerateArray())
            foreach (var video in row.GetProperty("video_files").EnumerateArray())
                yield return (row, video.GetProperty("playable_video"));
        }
    }

    private async Task<(string Title, Uri Player)> Find(Lecture item, CancellationToken ct)
    {
        var path = item.Kind switch
        {
            "workshops" => $"workshops/{item.Event}/workshop_videos.json",
            "summer-schools" => $"summer_schools/{item.Event}/summer_school_schedules_notes.json",
            _ => null
        };
        var schedule = $"videos/schedule_videos.json?id={item.Event}&search=";
        foreach (var address in path == null ? new[] { schedule } : new[] { path, schedule })
        {
            using var json = JsonDocument.Parse(await Page(http, new(Home + "api/" + address), 16 << 20, ct));
            foreach (var (row, video) in Videos(json.RootElement))
            {
                if (row.ValueKind != JsonValueKind.Object || row.GetProperty("id").ToString() != item.Schedule
                    || video.ValueKind != JsonValueKind.Object
                    || !video.TryGetProperty("playable", out var playable) || playable.ValueKind != JsonValueKind.True
                    || video.GetProperty("video_file_url").GetString() is not { } link
                    || !Regex.IsMatch(link, @"\Ahttps://player\.vimeo\.com/video/" + item.Video + @"(?:\?h=[a-zA-Z0-9]{1,64})?\z"))
                    continue;
                var title = row.GetProperty("title").GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(title) || title.Contains("://") || title.Contains("?h="))
                    title = "SLMath " + item.Video;
                return (title, new Uri(link));
            }
        }
        throw new InvalidDataException("官网讲次已变化或缺少对应的 Vimeo 录像，请更新清单。");
    }

    public async Task<Catalog> Resolve(string input, CancellationToken token)
    {
        var item = Parse(input) ?? throw new InvalidDataException("请使用 SLMath 清单中的录像入口。");
        var (title, _) = await Find(item, token);
        var root = new Node(item.Video, title) { File = DescribeFile(input) };
        return new(Id, title, input, null, root, root.Id, [root.Id], [new("当前录像", root.Id)], []);
    }

    private static (Uri Master, double Duration) Hls(string html, string id)
    {
        var match = Regex.Match(html, @"\bwindow\.playerConfig\s*=\s*(?=\{)");
        if (match.Success)
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(html[(match.Index + match.Length)..]));
            using var config = JsonDocument.ParseValue(ref reader);
            var video = config.RootElement.GetProperty("video");
            var duration = video.GetProperty("duration").GetDouble();
            if (video.GetProperty("id").ToString() == id && duration is > 0 and < int.MaxValue
                && (!video.TryGetProperty("live_event", out var live) || live.ValueKind == JsonValueKind.Null)
                && config.RootElement.GetProperty("request").GetProperty("files").TryGetProperty("hls", out var hls))
            {
                var cdn = hls.GetProperty("cdns").GetProperty(hls.GetProperty("default_cdn").GetString()!);
                if (cdn.TryGetProperty("avc_url", out var url) && Uri.TryCreate(url.GetString(), UriKind.Absolute, out var master)
                    && VimeoTransfer.Allowed(master) && master.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                    return (master, duration);
            }
        }
        throw new InvalidDataException("无法验证对应的 Vimeo HLS 录像。");
    }

    private async Task<Manifest> Plan(ResourceRef file, Options options, CancellationToken ct)
    {
        if (file.Site != Id || Parse(Home + file.Key) is not { } item || options.Format != ""
            || options.Media is not { Mode: MediaMode.VideoAndAudio, Container: "mp4", Codec: "" or "h264",
                Audio: "" or "aac", QualityLimit: >= 0, AudioTrack: "", FrameRate: 0, Range: "",
                AudioBitrate: 0, EmbedChapters: false } spec)
            throw new InvalidDataException("SLMath 录像标识或输出规格无效。");
        try
        {
            var (_, url) = await Find(item, ct);
            var (master, seconds) = Hls(await Page(player, url, 2 << 20, ct), item.Video);
            return await transfer.ReadHls(master, seconds, spec.QualityLimit, ct);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or HttpRequestException)
        {
            throw new InvalidDataException("无法核对 SLMath 讲次或 Vimeo 播放器。");
        }
    }

    public async Task<Availability> Inspect(Resource file, Options options, CancellationToken token)
    {
        if (file.Extension != "mp4" || file.TypeId != "video")
            throw new InvalidDataException("SLMath 仅支持 MP4 视频。");
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var plan = await Plan(file.Reference, options, token);
                int quality = Math.Min(plan.Width, plan.Height);
                return new(Extension: "mp4", Media: new(Qualities: [new(quality, $"{quality}p")]));
            }
            catch (VimeoTransfer.Expired) when (attempt == 0) { token.ThrowIfCancellationRequested(); }
        }
    }

    public async Task Download(Output output, string work, bool allowRestart, IProgress<Transfer> progress,
        CancellationToken token)
    {
        var mediaTools = await tools.Ensure(progress, token);
        var (plan, files) = await transfer.Fetch(output.File.Key, () => Plan(output.File, output.Options, token),
            work, allowRestart, progress, token);
        progress.Report(new("封装点播", Recovery: Recovery.Step));
        await mediaTools.Mux(files, false, output.Path, output.Options.Media!, plan.Seconds, token,
            new(new("mp4", "mp4"), "h264", "aac", plan.Width, plan.Height),
            new(Video: new(0), Audio: new(files.Length - 1)));
    }
}
