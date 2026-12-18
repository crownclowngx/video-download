#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Providers.Vimeo;

var dir = Directory.CreateTempSubdirectory("shiliu-vimeo-");
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var ct = stop.Token;
try
{
    var data = new LocalData(dir.FullName);
    var workspace = new Workspace(data);
    var tools = workspace.Data.MediaToolDirectory = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
        ?? LocalData.Default().Location("tools/8.1.2");
    var media = new MediaTools(data, workspace);
    using var fixture = new Server();
    using var transport = new VimeoTransfer(new Bandwidth(), fixture);
    var site = new VimeoSite(fixture, transport, media);
    var fallback = new Trap();
    var resolver = new InputResolver(new Sites([fallback,site], [], new(WebInputs.Candidates, fallback.Id, site.Id)));
    const string link = "https://vimeo.com/123";
    foreach (var url in new[] { link + "/private-value", "https://player.vimeo.com/video/123?h=private-value" })
    {
        var failure = await resolver.Resolve(resolver.Prepare(url).Single(), ct);
        Check(failure is InputFailure f && !f.Reason.Contains("private-value") && fixture.Items == 0,
            "拒绝未授权的非公开入口且不外发");
    }
    foreach (var fault in new[] { "full", "drm", "restricted" })
    {
        fixture.Fault = fault;
        Check(await resolver.Resolve(resolver.Prepare(link).Single(), ct) is InputFailure && fallback.Calls == 0,
            "专属失败不改道 " + fault);
    }
    fixture.Fault = "";
    async Task Encode(params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(tools,"ffmpeg.exe")) {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dir.FullName,
            ArgumentList = { "-nostdin", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24:duration=4",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=4" }
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var p = Process.Start(start)!;
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0) throw new Exception("夹具生成失败");
    }
    await Encode("-c:v","libx264","-g","24","-c:a","aac","-f","hls","-hls_time","1","-hls_flags","single_file",
        "-hls_playlist_type","vod","single.m3u8");
    foreach (var name in new[] { "picture", "sound" })
        await Encode("-map",name == "picture" ? "0:v" : "1:a", "-c:v","libx264","-g","24","-c:a","aac",
            "-f","hls","-hls_time","1","-hls_segment_type","fmp4","-hls_fmp4_init_filename",name + ".mp4",
            "-hls_playlist_type","vod",name + ".m3u8");
    await Encode("-c:v","libx264","-g","24","-c:a","aac","-f","dash","-seg_duration","1",
        "-use_template","1","-use_timeline","1","vod.mpd");
    foreach (var file in dir.GetFiles()) fixture.Data[file.Name] = File.ReadAllBytes(file.FullName);
    fixture.Data["master.m3u8"] = Encoding.UTF8.GetBytes("""
        #EXTM3U
        #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="main",NAME="default",DEFAULT=YES,URI="sound.m3u8"
        #EXT-X-STREAM-INF:BANDWIDTH=1000000,RESOLUTION=320x180,CODECS="avc1.4d,mp4a.40.2",AUDIO="main"
        picture.m3u8
        """);
    foreach (var name in new[] { "single.m3u8", "master.m3u8", "vod.mpd" })
    {
        fixture.Name = name;
        var catalog = await site.Resolve("https://player.vimeo.com/video/123",ct);
        var selection = new Selection(catalog);
        foreach (var redirect in new[] { "private", "loop" })
        {
            fixture.Fault = redirect;
            await Reject<InvalidDataException>(() => site.Inspect(catalog.Root.File!, selection.For(catalog.Root), ct));
        }
        fixture.Fault = "redirect";
        var plan = await Preflight.Check(selection, dir.FullName, new Sites([site], []), workspace, ct);
        fixture.Fault = "";
        Check(catalog.Source == link && plan.Ready.Count == 1, name + " 规范入口与预检 " + string.Join(",",plan.Problems));
        var work = Directory.CreateDirectory(data.Location("test-" + name)).FullName;
        var output = plan.Ready.Single().Output with { Path = Path.Combine(work, "final.mp4") };
        Task Run(CancellationToken token) => site.Download(output,work,false,new Progress<Transfer>(),token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        fixture.Interrupt = cancel;
        await Reject<OperationCanceledException>(() => Run(cancel.Token));
        fixture.Interrupt = null;
        fixture.Version++;
        await Reject<RestartRequired>(() => Run(ct));
        fixture.Version--;
        fixture.Fault = "expire";
        await Run(ct);
        Check(File.Exists(output.Path) && fixture.Fault == "" && Directory.EnumerateFiles(work,"*.m3u8")
            .All(p => !File.ReadAllText(p).Contains("https:")), name + " 暂停、版本、过期刷新、本地化和 FFprobe");
        var key = name == "master.m3u8" ? "picture.m3u8" : name;
        var original = Encoding.UTF8.GetString(fixture.Data[key]);
        var broken = name.EndsWith(".mpd") ? new[] {
            original.Replace("type=\"static\"", "type=\"dynamic\""),
            original.Replace("<SegmentTimeline>", "<SegmentTimeline><S t=\"7\" d=\"1\"/>"),
            original.Replace("<Period ", "<ContentProtection/><Period "),
            original.Replace("$Number%05d$", "same")
        } : new[] {
            original.Replace("#EXT-X-ENDLIST",""),
            original.Replace("#EXTINF:", "#EXT-X-GAP\n#EXTINF:"),
            original.Replace("#EXTM3U", "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128"),
            original.Replace("#EXTM3U", "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:21")
        };
        foreach (var bad in broken)
        {
            if (bad == original) throw new Exception("负例未生成");
            fixture.Data[key] = Encoding.UTF8.GetBytes(bad);
            await Reject<InvalidDataException>(() => site.Inspect(catalog.Root.File!, output.Options, ct));
        }
        fixture.Data[key] = Encoding.UTF8.GetBytes(original);
        fixture.Fault = "missing";
        await Reject<InvalidDataException>(() => Run(ct));
        fixture.Fault = "";
        Console.WriteLine($"PASS {name} 保护、错序、缺片与不完整清单");
    }
}
finally { dir.Delete(true); }

static void Check(bool ok,string title) { if (!ok) throw new Exception(title); Console.WriteLine("PASS " + title); }
static async Task Reject<T>(Func<Task> run) where T : Exception
{
    try { await run(); }
    catch (T) { return; }
    throw new Exception("预期 " + typeof(T).Name);
}

sealed class Trap : ISite
{
    public string Id => "trap";
    public string Name => "访客";
    public int Calls;
    public bool Matches(string input) => true;
    public Task<Catalog> Resolve(string input, CancellationToken token) { Calls++; throw new Exception(); }
    public Task<Availability> Inspect(Resource file, Options options, CancellationToken token) => throw new Exception();
    public Task Download(Output output, string work, bool allowRestart, IProgress<Transfer> progress, CancellationToken token)
        => throw new Exception();
}

sealed class Server : HttpMessageHandler, IMediaExtractor
{
    public Dictionary<string,byte[]> Data = [];
    public string Name = "master.m3u8", Fault = "";
    public int Version = 1, Items;
    public CancellationTokenSource? Interrupt;
    private int reads;
    public Task<ToolVersions> Probe(CancellationToken ct) => throw new NotSupportedException();
    public Task<MediaPage> Page(ExtractionScope scope, Uri page,int offset,int count,CancellationToken ct)
        => throw new NotSupportedException();
    public Task<PlaybackItem> Item(ExtractionScope scope, Uri page, CancellationToken ct)
    {
        Items++;
        if (Fault == "restricted") throw new UnauthorizedAccessException();
        return Task.FromResult(new PlaybackItem("123","测试",4,"not_live", [new() {
            Address = new("https://fixture.vimeocdn.com/" + Name + "?sig=private-value"),
            Protocol = Fault == "full" ? "https" : Name.EndsWith(".mpd") ? "http_dash_segments" : "m3u8_native",
            Video = "avc1.42", Audio = "mp4a.40.2", Width = 320, Height = 180, Protected = Fault == "drm"
        }]));
    }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var name = request.RequestUri!.AbsolutePath[1..];
        if (request.RequestUri.IsLoopback || request.Headers.Contains("Cookie") || request.Headers.Authorization != null)
            throw new Exception("越界请求");
        if (Fault is "private" or "loop" || Fault == "redirect" && request.RequestUri.IdnHost == "fixture.vimeocdn.com")
        {
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri(Fault == "private" ? "https://127.0.0.1/file" :
                "https://mirror.vimeocdn.com/" + name);
            return Task.FromResult(response);
        }
        var bytes = Data[name];
        if (!name.EndsWith(".mpd") && !name.EndsWith(".m3u8"))
        {
            if (Interrupt != null && ++reads % 2 == 0) { Interrupt.Cancel(); ct.ThrowIfCancellationRequested(); }
            if (Fault == "expire") { Fault = ""; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)); }
            if (Fault == "missing") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
        var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        if (request.Headers.Range?.Ranges.Single() is { } range)
        {
            int start = (int)range.From!.Value, end = (int)range.To!.Value;
            result.StatusCode = HttpStatusCode.PartialContent;
            result.Content = new ByteArrayContent(bytes,start,end-start+1);
            result.Content.Headers.ContentRange = new(start,end,bytes.Length);
        }
        result.Headers.ETag = new EntityTagHeaderValue($"\"v{Version}\"");
        return Task.FromResult(result);
    }
}
