#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using VideoDownload.Core;
using VideoDownload.Infrastructure;
using VideoDownload.Manifests;
using VideoDownload.Infrastructure.Storage;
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
    if (OperatingSystem.IsWindows())
    {
        var delayed = new TaskCompletionSource<CookieContainer>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var account = new VimeoAccount(data, _ => delayed.Task);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var started = new TaskCompletionSource<LoginStep>(TaskCreationOptions.RunContinuationsAsynchronously);
        var login = account.Login(new Progress<LoginStep>(step => started.TrySetResult(step)),cancel.Token);
        var step = await started.Task.WaitAsync(ct);
        Check(step.Web == null && step.Message.Contains("Edge") && step.Message.Contains("Google"),
            "Vimeo 第三方登录交给独立浏览器，避免嵌入页拦截弹窗");
        cancel.Cancel();
        delayed.SetResult(new CookieContainer());
        await Reject<OperationCanceledException>(() => login);
        Check(account.Account == null && !await account.Validate(ct) && !File.Exists(data.Location("vimeo.session")),
            "取消账号登录不产生已验证状态或会话文件");
        var foreign = new CookieContainer();
        foreign.Add(new Cookie("vimeo","fixture","/","accounts.google.com"));
        using var isolated = new VimeoAccount(data, _ => Task.FromResult(foreign));
        await Reject<InvalidOperationException>(() => isolated.Login(new Progress<LoginStep>(),ct));
        Check(isolated.Account == null && !File.Exists(data.Location("vimeo.session")),
            "第三方页面的同名模拟数据不能代替 Vimeo 身份");
    }
    var workspace = new Workspace(new WorkspaceFile(data), new OutputStorage());
    var tools = workspace.Data.MediaToolDirectory = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
        ?? LocalData.Default().Location("tools/8.1.2");
    var media = new MediaTools(data, workspace.Preferences);
    using var fixture = new Server();
    using var transport = new VimeoTransfer(new Bandwidth(), fixture);
    var site = new VimeoSite(fixture, transport, media, workspace.Storage);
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
    foreach (var (fault, reason) in new[] { ("Password","密码"), ("Embedding","嵌入"), ("Team","团队"), ("Restricted","账号授权") })
    {
        fixture.Fault = fault;
        Check(await resolver.Resolve(resolver.Prepare(link).Single(), ct) is InputFailure f
            && f.Reason.Contains(reason) && f.LoginSite == null && fallback.Calls == 0,
            "未支持的授权方式不要求登录也不改道 " + reason);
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
    await Encode("-c:v","libx264","-g","24","-c:a","aac","-f","dash","-seg_duration","1",
        "-init_seg_name","n-init-$RepresentationID$.mp4","-media_seg_name","n-$RepresentationID$-$Number$.m4s",
        "-use_template","1","-use_timeline","0","number.mpd");
    foreach (var file in dir.GetFiles()) fixture.Data[file.Name] = File.ReadAllBytes(file.FullName);
    fixture.Data["master.m3u8"] = Encoding.UTF8.GetBytes("""
        #EXTM3U
        #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="main",NAME="default",DEFAULT=YES,URI="sound.m3u8"
        #EXT-X-STREAM-INF:BANDWIDTH=1000000,RESOLUTION=320x180,CODECS="avc1.4d,mp4a.40.2",AUDIO="main"
        picture.m3u8
        """);
    // 桌面使用官方播放器。走实际本地清单、离线列出、预检、重启恢复与队列发布。
    {
        var browser = new Player();
        using var remote = new VimeoTransfer(new Bandwidth(), fixture, () => 3, retries: 2);
        var vimeo = new VimeoSite(browser, remote, media, workspace.Storage);
        var sites = new Sites([vimeo, fallback], [], new(WebInputs.Candidates, fallback.Id, vimeo.Id));
        var inputs = new InputResolver(sites);
        var library = new ManifestLibrary(new ManifestFiles(data));
        var local = new ManifestDownloads(library, sites, inputs);
        sites.All.Add(local.Id, local);
        var path = data.Location("course.json");
        var group = new ManifestNode { Id = "videos", Type = "group", Title = "视频",
            Children = Enumerable.Range(1, 16).Select(i => new ManifestNode {
                Type = "source", Title = $"第 {i} 讲", Id = $"lesson-{i}",
                Url = "https://player.vimeo.com/video/" + (122 + i)
            }).ToList() };
        File.WriteAllBytes(path, ManifestFormat.Export(new Manifest {
            SchemaVersion = 1, Id = "course", Title = "课程", Items = [group] }));
        var shelf = library.Open(path);
        var request = ManifestDownloads.Request(shelf, group, false);
        var selection = new Selection(((ResolvedInput)await inputs.Resolve(request, ct)).Catalog);
        await selection.ResolveSelected(ct);
        var nodes = selection.Nodes.Where(n => n.File != null).ToArray();
        Check(nodes.Length == 16 && nodes.All(n => n.File!.Site == vimeo.Id && !n.HasMore &&
            n.File.DeferSample && n.File.InspectOnDownload) &&
            nodes.Select(n => n.File!.Key).Distinct().Count() == 16 && browser.Calls == 0,
            "16 条播放器链接离线绑定 Vimeo，打开选择页不请求首讲样本");
        var first = nodes[0].File!;
        var intent = selection.For(nodes[0]);
        Check(first.Profile!.Media!.QualityLimits!.Any(q => q.Limit == 720), "无样本也可选择画质上限");
        selection.SetBatch(first, intent with { Media = intent.Media! with { QualityLimit = 720 } });
        selection.Override(nodes[1], intent with { Media = intent.Media! with { QualityLimit = 360 } });
        var batch = await Preflight.Check(selection, dir.FullName, sites, workspace, ct);
        Check(batch.Ready.Count == 16 && batch.UnknownSizes == 16 && batch.Problems.Count == 0 &&
            batch.Ready.All(p => p.Output.Options.Media?.QualityLimit == (p.Node == nodes[1] ? 360 : 720)) &&
            browser.Calls == 0, "整批入队前零次请求，保留统一画质与单讲覆盖");
        Check(workspace.Data.DownloadLimit(vimeo) == 2 && vimeo.SupportsParallelDownloads,
            "Vimeo 默认共享两个文件下载位置");
        const string playerLink = "https://player.vimeo.com/video/123";
        Check(vimeo.DescribeFile(playerLink + "?h=private-value") == null &&
            vimeo.DescribeFile(link + "/private-value") == null &&
            vimeo.DescribeFile(link + "/private-value/..") == null &&
            vimeo.DescribeFile("https://player.vimeo.com.example/video/123") == null,
            "拒绝将非公开和外站链接转为裸编号");
        var direct = ((ResolvedInput)await inputs.Resolve(inputs.Prepare("观看 " + playerLink).Single(), ct)).Catalog;
        await Preflight.Check(new Selection(direct), dir.FullName, sites, workspace, ct);
        Check(direct.Title == "示例讲次" && direct.Source == link && direct.Root.File!.Reference == first.Reference &&
            direct.Root.File.DeferSample && browser.Calls == 1, "直链只查一次标题，与清单引用相同");
        var limiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.Hold = limiter.Task;
        var active = sites.Inspect(first, intent, ct);
        var waiting = sites.Inspect(nodes[1].File!, intent, ct);
        Check(browser.Calls == 2 && !waiting.IsCompleted, "播放器串行取址，第二讲等待首讲解析结束");
        limiter.SetException(new SitePauseRequired("暂时限流"));
        await Reject<SitePauseRequired>(() => active);
        await Reject<SitePauseRequired>(() => waiting);
        browser.Hold = null;
        Check(browser.Calls == 2, "限流时等待中的解析不再访问下一讲");
        var space = new NoSpace();
        var constrained = new VimeoSite(browser, remote, media, space);
        var candidate = batch.Ready[0].Output;
        await Reject<InvalidDataException>(() => constrained.Download(candidate with { Path = "wrong.webm" },
            dir.FullName, false, new Progress<Transfer>(), ct));
        Check(browser.Calls == 2, "错误成品后缀在取址前拒绝");
        await Reject<IOException>(() => constrained.Download(candidate, dir.FullName, false, new Progress<Transfer>(), ct));
        Check(space.Required >= 1_000_000 && browser.Calls == 3 && !File.Exists(candidate.Path),
            "按选中码率和时长核对分段与成品空间，不足时不写媒体");
        foreach (var fault in new[] { "id", "live", "drm", "origin", "progressive", "json" })
        {
            browser.Fault = fault;
            Check(await inputs.Resolve(inputs.Prepare(playerLink).Single(), ct) is InputFailure f &&
                !f.Reason.Contains("private-value") && fallback.Calls == 0, "播放器拒绝错误来源且不改道 " + fault);
        }
        selection.Select([nodes[0].Id]);
        browser.Fault = "login";
        var before = browser.Calls;
        var plan = await Preflight.Check(selection, dir.FullName, sites, workspace, ct);
        Check(plan.Ready.Count == 1 && plan.Problems.Count == 0 && browser.Calls == before, "单选入队不依赖在线身份");
        Check(await sites.Inspect(first, selection.For(nodes[0]), ct) is { Access: Access.Required, LoginSite: VimeoSite.SiteId }
            && browser.Calls == before + 1, "主动核对仍能提示 Vimeo 登录");
        workspace.Data.Jobs.Add(new() { Title = "课程", Site = local.Id, Source = selection.Catalog.Source,
            Directory = dir.FullName, Files = [new(plan.Ready.Single().Output)] });
        new WorkspaceFile(data).Save(workspace.Data);
        var restored = new Workspace(new WorkspaceFile(data), new OutputStorage());
        var job = restored.Data.Jobs.Single();
        var entry = job.Files.Single();
        var queue = new DownloadQueue(sites, restored, new TemporaryCleanup(restored, new TemporaryDirectory()));
        queue.Pump();
        while (!queue.Idle) await Task.Delay(20, ct);
        Check(entry.State == Status.Login && entry.RequiredSite == vimeo.Id && !File.Exists(entry.Output.Path),
            "实际执行时发现登录过期，保留原任务等待 Vimeo 登录");
        browser.Fault = "";
        queue.Authenticated(vimeo.Id);
        fixture.Fault = "temporary";
        before = browser.Calls;
        queue.Pump();
        while (!queue.Idle) await Task.Delay(20, ct);
        Check(entry.State == Status.Completed && File.Exists(entry.Output.Path) &&
            job.Site == local.Id && entry.Output.File == direct.Root.File!.Reference &&
            fixture.Fault == "" && browser.Calls == before + 1 &&
            !File.ReadAllText(data.Location("workspace.json")).Contains("private-value"),
            "重启后按 Vimeo 重新取址，分片并发和短暂失败重试后校验发布，不保存临时地址");
    }
    foreach (var name in new[] { "single.m3u8", "master.m3u8", "vod.mpd", "number.mpd" })
    {
        fixture.Name = name;
        var catalog = await site.Resolve("https://player.vimeo.com/video/123",ct);
        var selection = new Selection(catalog);
        fixture.Fault = "stale";
        int before = fixture.Items;
        await site.Inspect(catalog.Root.File!, selection.For(catalog.Root), ct);
        Check(fixture.Items == before + 2 && fixture.Fault == "", name + " 清单失效后仅重新解析一次");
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
        var updates = new Reports();
        Task Run(CancellationToken token) => site.Download(output,work,false,updates,token);
        fixture.Fault = "html";
        await Reject<InvalidDataException>(() => Run(ct));
        fixture.Fault = "";
        Check(!File.Exists(output.Path) && !Directory.EnumerateFiles(work,"*.json").Any(),
            name + " 拒绝伪装成片段的页面且不记录断点");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        fixture.Interrupt = cancel;
        await Reject<OperationCanceledException>(() => Run(cancel.Token));
        fixture.Interrupt = null;
        fixture.Version++;
        await Reject<RestartRequired>(() => Run(ct));
        fixture.Version--;
        updates.Values.Clear();
        fixture.Fault = "expire-second";
        await Run(ct);
        Check(File.Exists(output.Path) && fixture.Fault == "" && Directory.EnumerateFiles(work,"*.m3u8")
            .All(p => !File.ReadAllText(p).Contains("https:")), name + " 暂停、版本、过期刷新、本地化和 FFprobe");
        var files = Directory.GetFiles(work, "stream*.json").Select(p => new FileInfo(p[..^5])).ToArray();
        var bytes = files.Sum(f => f.Length);
        var segments = updates.Values.Where(p => p.Recovery == Recovery.Segment).ToList();
        var refresh = segments.FindIndex(p => p.Stage == "正在刷新点播地址");
        Check(refresh > 0 && segments[refresh].Received > 0 && segments[refresh + 1].Received == segments[refresh].Received
            && segments.Take(refresh + 1).All(p => p.Speed == 0) && segments.All(p => p.Received <= bytes)
            && segments[^1].Received == bytes && updates.Values.Last() is { Recovery: Recovery.Step, Speed: 0 },
            name + " 复核不测速，刷新保留有效字节，封装清零速度");
        Check(segments[^1].Stage.StartsWith($"分片 {files.Length}/{files.Length}") &&
            (name == "single.m3u8" ? segments.All(p => p.Total == bytes)
                : segments.All(p => p.Total == null) && segments[^1].Stage.EndsWith($"{1d:P1}")),
            name + " 明确范围才报总字节，分片计数包括音视频与初始化段");
        if (name == "master.m3u8")
        {
            var sample = Directory.CreateDirectory(data.Location("sample")).FullName;
            using var slow = new Server { Data = fixture.Data, Fault = "partial" };
            using var parallel = new VimeoTransfer(new Bandwidth(), slow, () => 3, retries: 1);
            var playerSite = new VimeoSite(new Player(), parallel, media, workspace.Storage);
            var reports = new Reports();
            await playerSite.Download(output with { Path = Path.Combine(sample, "sample.mp4") }, sample, false, reports, ct);
            var reads = reports.Values.Where(p => p.Recovery == Recovery.Segment).ToList();
            var partial = reads.FindIndex(p => p.Speed > 0 && p.Received == 256 && p.Stage.StartsWith("分片 0/"));
            Check(partial >= 0 && reads.Skip(partial + 1).Any(p => p.Received == 0)
                && reads[^1].Received == bytes && reads[^1].Stage == segments[^1].Stage,
                "首片未完成即有速度，部分读取失败回退，并发重试不重复记账");
        }
        var key = name == "master.m3u8" ? "picture.m3u8" : name;
        var original = Encoding.UTF8.GetString(fixture.Data[key]);
        var broken = name.EndsWith(".mpd") ? new[] {
            original.Replace("type=\"static\"", "type=\"dynamic\""),
            name == "vod.mpd" ? original.Replace("<SegmentTimeline>", "<SegmentTimeline><S t=\"7\" d=\"1\"/>")
                : original.Replace("timescale=\"1000000\"", "timescale=\"0\""),
            original.Replace("<Period ", "<ContentProtection/><Period "),
            original.Replace(name == "vod.mpd" ? "$Number%05d$" : "$Number$", "same")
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
        if (name == "single.m3u8")
        {
            var overlap = System.Text.RegularExpressions.Regex.Replace(original, @"(#EXT-X-BYTERANGE:\d+)@\d+", "$1@0");
            if (overlap == original) throw new Exception("未产生重叠范围");
            fixture.Data[key] = Encoding.UTF8.GetBytes(overlap);
            await Reject<InvalidDataException>(() => site.Inspect(catalog.Root.File!, output.Options, ct));
            fixture.Data[key] = Encoding.UTF8.GetBytes(original);
            Console.WriteLine("PASS 同一 TS 对象范围重叠时拒绝");
        }
        if (name == "master.m3u8")
        {
            var master = fixture.Data[name];
            fixture.Data[name] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(master)
                .Replace("GROUP-ID=\"main\"", "GROUP-ID=\"other\""));
            await Reject<InvalidDataException>(() => site.Inspect(catalog.Root.File!, output.Options, ct));
            fixture.Data[name] = master;
            Console.WriteLine("PASS 音频组丢失不回退视频单轨");
        }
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

sealed class Player : IVimeoPlayer
{
    public int Calls;
    public Task<string>? Hold;
    public string Fault = "";
    public Task<string> Read(string id, CancellationToken token)
    {
        Calls++;
        if (Hold != null) return Hold.WaitAsync(token);
        if (id != "123") throw new Exception("请求了未选择的讲次");
        if (Fault == "login") throw new LoginRequired("需要登录", VimeoSite.SiteId);
        const string page = """
            window.playerConfig = {"video":{"id":123,"title":"示例讲次","duration":4,"live_event":null,"drm":false},
            "request":{"files":{"hls":{"default_cdn":"a","cdns":{"a":{"avc_url":"https://fixture.vimeocdn.com/master.m3u8?sig=private-value"}}}}}};
            """;
        return Task.FromResult(Fault switch
        {
            "id" => page.Replace("123", "124"),
            "drm" => page.Replace("false", "true"),
            "live" => page.Replace("null", "{}"),
            "origin" => page.Replace("fixture.vimeocdn.com", "foreign.example"),
            "progressive" => page.Replace("hls", "progressive"),
            "json" => page.Replace("123", "private-value"),
            _ => page
        });
    }
}

sealed class NoSpace : IOutputStorage
{
    public long Required;
    public bool Exists(string path) => throw new NotSupportedException();
    public (long Length, DateTime WriteUtc)? Inspect(string path) => throw new NotSupportedException();
    public void CheckDirectory(string directory, long estimated)
    {
        Required = estimated;
        throw new IOException("空间不足");
    }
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

sealed class Reports : IProgress<Transfer>
{
    public List<Transfer> Values { get; } = [];
    public void Report(Transfer value) { lock (Values) Values.Add(value); }
}

sealed class PartialRead(byte[] data) : MemoryStream(data)
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        if (Position == 0) return await base.ReadAsync(buffer[..256], token);
        await Task.Delay(800, token);
        throw new HttpRequestException("模拟分片中断");
    }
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
        if (Enum.TryParse<ExtractionError>(Fault, out var error)) throw new ExtractionException(error);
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
        if (Fault == "stale") { Fault = ""; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Gone)); }
        if (!name.EndsWith(".mpd") && !name.EndsWith(".m3u8"))
        {
            if (Fault == "temporary" && name.EndsWith(".m4s"))
            {
                Fault = "";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            if (Fault == "html") bytes = new byte[bytes.Length];
            if (Interrupt != null && ++reads % 2 == 0) { Interrupt.Cancel(); ct.ThrowIfCancellationRequested(); }
            if (Fault == "expire") { Fault = ""; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)); }
            if (Fault == "expire-second") Fault = "expire";
            if (Fault == "partial")
            {
                Fault = "";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StreamContent(new PartialRead(bytes)) });
            }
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
