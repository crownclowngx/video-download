#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;

// 独立实验，不加载工作区或日常浏览器。每次运行都创建新的解析器进程。
var root = LocalData.Default().Location("tools/youtube-probe");
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; timeout.Cancel(); };
var ct = timeout.Token;
try
{
    if (args is ["login"])
    {
        var browser = Environment.GetEnvironmentVariable("SHILIU_FIREFOX")
            ?? Path.Combine(root, "core", "firefox.exe");
        if (!Path.IsPathFullyQualified(browser) || !File.Exists(browser))
            throw new InvalidOperationException("请将 SHILIU_FIREFOX 设为 Firefox 可执行文件的完整路径。");
        var profile = Directory.CreateDirectory(LocalData.Default().Location("youtube-phase0/profile"));
        Process.Start(new ProcessStartInfo(browser) {
            UseShellExecute = false,
            ArgumentList = { "-no-remote", "-profile", profile.FullName, "https://www.youtube.com/" }
        })?.Dispose();
        Console.WriteLine("在专用 Firefox 中登录 YouTube，关闭此浏览器后运行 check session。");
        return;
    }
    if (args is ["check", "guest" or "session"])
    {
        var signedIn = (await Resolve(args[1], "", ct))["signedIn"]!.GetValue<bool>();
        Console.WriteLine(signedIn ? "YouTube 服务端确认已登录" : "YouTube 服务端返回访客");
        Environment.ExitCode = signedIn == (args[1] == "session") ? 0 : 1;
        return;
    }
    if (args is not (["sample", "guest" or "session"] or ["offline"]))
        throw new InvalidOperationException("用法：login | check guest/session | sample guest/session | offline");
    var folder = Directory.CreateTempSubdirectory("shiliu-yt-");
    try
    {
        var data = new LocalData(folder.FullName);
        var workspace = new Workspace(new WorkspaceFile(data), new OutputStorage());
        workspace.Data.MediaToolDirectory = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
            ?? LocalData.Default().Location("tools/8.1.2");
        if (!MediaTools.HasPair(workspace.Data.MediaToolDirectory))
            throw new InvalidOperationException("请指定 SHILIU_FFMPEG_DIR。");
        var media = await new MediaTools(data, workspace.Preferences).Ensure(new Progress<Transfer>(), ct);
        var budget = new Bandwidth();
        budget.Configure(2, 0);
        var offline = args[0] == "offline";
        using var fixture = offline ? await Fixture.Create(workspace.Data.MediaToolDirectory, folder.FullName, ct) : null;
        using var http = new HttpClient((HttpMessageHandler?)fixture ?? new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false
        });
        var info = fixture?.Info ?? await Resolve(args[1], "DTi8wZ1a1TA", ct);
        var (video, audio) = SelectTracks(info);
        var seconds = (long)Math.Round(info["duration"]!.GetValue<double>());
        if (seconds is <= 0 or > 15)
            throw new InvalidDataException("测试片时长异常。");
        Console.WriteLine($"选择 {video["height"]}p H.264 + AAC，时长 {seconds}s");
        var v = data.Location("video.mp4");
        var a = data.Location("audio.m4a");
        var output = data.Location("muxed.mp4");
        await Fetch(http, budget, video, v, ct);
        await Fetch(http, budget, audio, a, ct);
        await media.Mux([v, a], false, output, new MediaOptions(), seconds, ct,
            new(new("mp4", "mp4"), "h264", "aac", (int)video["width"]!, (int)video["height"]!),
            new MediaMapping(new(0), new(1)));
        Console.WriteLine($"PASS {args[0]} FFmpeg + FFprobe，MP4 {new FileInfo(output).Length} bytes");
    }
    finally { folder.Delete(true); }
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex is InvalidDataException or InvalidOperationException or HttpRequestException or OperationCanceledException
        ? LocalData.Reason(ex) : $"实验失败（{ex.GetType().Name}）。");
    Environment.ExitCode = 1;
}

static string Script([CallerFilePath] string source = "") =>
    Path.Combine(Path.GetDirectoryName(source)!, "youtube", "resolve.py");

static async Task<JsonNode> Resolve(string mode, string id, CancellationToken ct)
{
    var start = new ProcessStartInfo("python.exe")
    {
        ArgumentList = { "-I", "-S", Script(), mode, id },
        UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardOutput = true, RedirectStandardError = true
    };
    using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动解析进程。");
    using var cancel = ct.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } });
    var output = process.StandardOutput.ReadToEndAsync();
    var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
    await Task.WhenAll(output, errors, process.WaitForExitAsync());
    ct.ThrowIfCancellationRequested();
    if (process.ExitCode != 0)
        throw new InvalidOperationException(process.ExitCode switch
        {
            10 => "解析器版本与实验基线不符。",
            11 => "尚无专用 Firefox 会话，请先运行 login。",
            13 => "服务端未明确返回登录状态，无法判断。",
            14 => "测试片身份或直播状态不符合预期。",
            15 => "本次解析的服务端身份为访客，停止带登录态的测试。",
            _ => $"解析失败（退出码 {process.ExitCode}），请检查运行环境及网络。"
        });
    return JsonNode.Parse(await output) ?? throw new InvalidDataException("解析结果为空。");
}

static (JsonNode Video, JsonNode Audio) SelectTracks(JsonNode info)
{
    var candidates = info["formats"]!.AsArray().OfType<JsonObject>()
        .Where(f => (string?)f["protocol"] == "https" && (f["has_drm"] == null || JsonNode.DeepEquals(f["has_drm"], false))
            && (long?)f["filesize"] is > 0 and <= 16_777_216).ToArray();
    var video = candidates.Where(f => (string?)f["acodec"] == "none" && (int?)f["height"] is > 0 and <= 1080
            && (int?)f["width"] > 0 && f["vcodec"]?.ToString().StartsWith("avc1.", StringComparison.Ordinal) == true)
        .MaxBy(f => (int)f["height"]!);
    var audio = candidates.Where(f => (string?)f["vcodec"] == "none" && (string?)f["acodec"] == "mp4a.40.2")
        .MaxBy(f => (long)f["filesize"]!);
    if (video == null || audio == null)
        throw new InvalidDataException("没有可验证的独立 H.264/AAC HTTPS 轨道，不回退整片。");
    return (video, audio);
}

static async Task Fetch(HttpClient http, ITransferBudget budget, JsonNode track, string path, CancellationToken ct)
{
    if (!Uri.TryCreate((string?)track["url"], UriKind.Absolute, out var uri)
        || uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo != ""
        || !uri.IdnHost.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("媒体地址不符合测试范围。");
    long size = (long)track["filesize"]!;
    const int block = 128 * 1024;
    var buffer = new byte[32768];
    await using var file = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    for (long start = 0; start < size; start += block)
    {
        var end = Math.Min(start + block, size) - 1;
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Range = new RangeHeaderValue(start, end);
        if ((string?)track["agent"] is { } agent)
            request.Headers.UserAgent.ParseAdd(agent);
        using var slot = await budget.Acquire(uri.IdnHost, ct);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var range = response.Content.Headers.ContentRange;
        if (response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes"
            || range.From != start || range.To != end || range.Length != size
            || response.Content.Headers.ContentLength != end - start + 1)
            throw new InvalidDataException($"分段响应不符合预期（HTTP {(int)response.StatusCode}）。");
        using var body = await response.Content.ReadAsStreamAsync(ct);
        int n;
        while ((n = await body.ReadAsync(buffer, ct)) != 0)
        {
            await budget.Wait(n, ct);
            if (file.Position + n > end + 1)
                throw new InvalidDataException("分段越界。");
            await file.WriteAsync(buffer.AsMemory(0, n), ct);
        }
        if (file.Position != end + 1)
            throw new InvalidDataException("分段不完整。");
    }
    Console.WriteLine($"C# {Path.GetFileName(path)}，{file.Position} bytes，{(size + block - 1) / block} 次 Range");
}

// 离线使用 FFmpeg 生成两条独立素材，以内存响应覆盖与联网样本相同的 Range 和合成路径。
sealed class Fixture(byte[] video, byte[] audio) : HttpMessageHandler
{
    public JsonNode Info { get; } = JsonNode.Parse($$"""
        {"duration":3,"formats":[
          {"protocol":"https","url":"https://fixture.googlevideo.com/full","filesize":999999,"height":1080,"width":1920,"vcodec":"avc1.4d","acodec":"mp4a.40.2"},
          {"protocol":"https","url":"https://fixture.googlevideo.com/drm","filesize":999999,"height":1080,"width":1920,"vcodec":"avc1.4d","acodec":"none","has_drm":true},
          {"protocol":"https","url":"https://fixture.googlevideo.com/video","filesize":{{video.Length}},"width":640,"height":360,"vcodec":"avc1.4d","acodec":"none"},
          {"protocol":"https","url":"https://fixture.googlevideo.com/audio","filesize":{{audio.Length}},"vcodec":"none","acodec":"mp4a.40.2"}
        ]}
        """)!;

    public static async Task<Fixture> Create(string tools, string folder, CancellationToken ct)
    {
        var v = Path.Combine(folder, "src.mp4");
        var a = Path.Combine(folder, "src.m4a");
        using var ffmpeg = Process.Start(new ProcessStartInfo(Path.Combine(tools, "ffmpeg.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = {
                "-v", "error", "-nostdin", "-f", "lavfi", "-i", "testsrc2=size=640x360:duration=3",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=3",
                "-map", "0:v", "-c:v", "libx264", "-preset", "ultrafast", v, "-map", "1:a", "-c:a", "aac", a
            }
        })!;
        await ffmpeg.WaitForExitAsync(ct);
        if (ffmpeg.ExitCode != 0)
            throw new InvalidDataException("生成离线媒体失败。");
        return new(await File.ReadAllBytesAsync(v, ct), await File.ReadAllBytesAsync(a, ct));
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var bytes = request.RequestUri!.AbsolutePath switch
        {
            "/audio" => audio, "/video" => video, _ => throw new InvalidDataException("误选了完整文件或 DRM。")
        };
        var range = request.Headers.Range!.Ranges.Single();
        var start = (int)range.From!.Value;
        var end = (int)range.To!.Value;
        var result = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(bytes, start, end - start + 1)
        };
        result.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, bytes.Length);
        return Task.FromResult(result);
    }
}
