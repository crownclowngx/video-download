#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Providers.NetEase;
using VideoDownload.Providers.Open163;
using VideoDownload.Providers.Study163;

static void Check(bool value, string label)
{
    if (!value) throw new Exception(label);
    Console.WriteLine("PASS " + label);
}

static async Task Fails<T>(Func<Task> action, string label) where T : Exception
{
    try { await action(); }
    catch (T) { Check(true, label); return; }
    throw new Exception(label);
}

var directory = Directory.CreateTempSubdirectory("shiliu-netease-");
try
{
    var data = new LocalData(directory.FullName);
    var workspace = new Workspace(new WorkspaceFile(data), new OutputStorage());
    var bin = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR") ?? LocalData.Default().Location("tools/8.1.2");
    workspace.Data.MediaToolDirectory = bin;
    var handler = new Responses();
    using var http = new CourseHttp(new Bandwidth(), handler);
    var transfer = new CourseTransfer(http, new MediaTools(data, workspace.Preferences));
    var openAuth = new OpenAccount(http, data);
    var studyAuth = new StudyAccount(http, data);
    var open = new OpenSite(openAuth, transfer);
    var study = new StudySite(studyAuth, transfer);
    var sites = new Sites([study, open], [studyAuth, openAuth]);
    var resolver = new InputResolver(sites);
    const string url = "https://open.163.com/newview/movie/free?pid=A&mid=B";
    const string mobile = "https://m.open.163.com/mobile/free/gb/video?mid=B&plid=A";
    const string course = "https://study.163.com/course/introduction/100.htm?lessonId=2";
    Check(resolver.Prepare($"课程 {course}，{url}").Length == 2 && !open.Matches("https://bad.open.163.com/newview/movie/free?pid=A")
        && !study.Matches("https://study.163.com.evil.org/course/introduction/100.htm"), "双站入口和域名隔离");
    var failure = await resolver.Resolve(resolver.Prepare(url).Single(), default);
    Check(failure is InputFailure { LoginSite: "open163" }, "公开课需要登录时保留原请求");
    await openAuth.Login(new Browser("open"), default);
    var cat = await open.Resolve(url, default);
    var selected = new Selection(cat);
    var resource = cat.Root.Walk().Single(n => n.Id == cat.Focus).File!;
    Check((await open.Resolve(mobile, default)).Key == cat.Key && selected.Plan(directory.FullName).Count == 1
        && resource.Key == "v1/free/A/B/video", "移动入口规范化，单集不扩大");
    await Fails<InvalidOperationException>(() => open.Resolve(url + "X", default), "指定集不存在时不会勾选整课");
    var info = await open.Inspect(resource, new(Media: new(QualityLimit: 2)), default);
    Check(info.Bytes == 321 && info.Media?.Qualities?.Length == 2, "缺少中档时遵守画质上限");
    await studyAuth.Login(new Browser("study"), default);
    var catalog = await study.Resolve(course, default);
    var file = catalog.Root.Walk().Single(n => n.File != null);
    Check(file.Title == "A;\"中文" && handler.Signatures == 0, "按引用顺序解析 DWR 及转义，目录不获取签名");
    var available = await study.Inspect(file.File!, new(), default);
    Check(available.Media?.Qualities?.Single().Limit == 1 && handler.Signatures == 1,
        "同一课时的签名与视频关联，忽略受保护来源");
    if (OperatingSystem.IsWindows())
    {
        var restored = new OpenAccount(http, data);
        Check(await restored.Validate(default) && restored.Account == "公开用户" &&
            !Encoding.UTF8.GetString(File.ReadAllBytes(data.Location("open163.session"))).Contains("open-demo"),
            "DPAPI 保存、重启复验与两站独立身份");
        handler.Rotate = true;
        await open.Resolve(url, default);
        Check(await new OpenAccount(http, data).Validate(default), "普通课程请求续期后重启使用更新的身份");
    }
    using (var cancel = new CancellationTokenSource())
    {
        await Fails<OperationCanceledException>(() => openAuth.Login(new Browser("open", cancel), cancel.Token),
            "取消新登录不影响旧会话");
        Check(openAuth.Account == "公开用户", "旧身份仍可用");
    }
    handler.Deny = true;
    await Fails<LoginRequired>(() => selected.RefreshIdentity("open163", default), "换号后重新读取受限目录");
    handler.Deny = false;
    await selected.RefreshIdentity("open163", default);
    Check(selected.Plan(directory.FullName).Count == 1, "换号后恢复原分集");
    if (MediaTools.HasPair(bin))
    {
        var exe = Path.Combine(bin, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        byte[] Sample(string extension)
        {
            var target = data.Location("sample." + extension);
            var config = new ProcessStartInfo(exe) { CreateNoWindow = true, UseShellExecute = false };
            foreach (var arg in new[] { "-v","error","-f","lavfi","-i","testsrc2=size=320x180:rate=25",
                "-f","lavfi","-i","sine=frequency=440","-t","2","-c:v","libx264","-preset","ultrafast",
                "-c:a","aac",target }) config.ArgumentList.Add(arg);
            using var p = Process.Start(config)!;
            p.WaitForExit();
            return File.ReadAllBytes(target);
        }
        handler.Mp4 = Sample("mp4");
        handler.Ts = Sample("ts");
        var work = directory.CreateSubdirectory("download").FullName;
        var output = new Output(resource.Reference, Path.Combine(work, "result.mp4"), new(Media: new(QualityLimit: 1)));
        using var pause = new CancellationTokenSource();
        await Fails<OperationCanceledException>(() => open.Download(output,work,false,new Meter(t =>
        {
            if (t.Received > 0) pause.Cancel();
        }), pause.Token), "暂停直链");
        handler.IgnoreRange = true;
        await Fails<RestartRequired>(() => open.Download(output,work,false,new Meter(),default), "忽略 Range 时不追加");
        handler.IgnoreRange = false;
        await open.Download(output,work,false,new Meter(),default);
        Check(handler.Resumed && File.ReadAllBytes(output.Path).SequenceEqual(handler.Mp4), "版本与摘要校验后按字节恢复，FFprobe 校验成功");

        var hls = directory.CreateSubdirectory("hls").FullName;
        var video = new Output(file.File!.Reference, Path.Combine(hls,"result.mp4"), new(Media:new()));
        handler.Protected = true;
        await Fails<InvalidOperationException>(() => study.Download(video,hls,false,new Meter(),default), "受保护的清单不请求密钥");
        handler.Protected = false;
        using var stop = new CancellationTokenSource();
        await Fails<OperationCanceledException>(() => study.Download(video,hls,false,new Meter(t =>
        {
            if (t.Received >= handler.Ts.Length) stop.Cancel();
        }),stop.Token), "完成首段后暂停");
        handler.NewVersion = true;
        await Fails<RestartRequired>(() => study.Download(video,hls,false,new Meter(),default), "清单变化要求确认重下");
        handler.NewVersion = false;
        await study.Download(video,hls,false,new Meter(),default);
        Check(handler.Reused && new FileInfo(video.Path).Length > 0, "复用首段、解析相对地址、合轨 TS 封装与时长校验");
        handler.HlsOnly = true;
        var hlsCourse = new Selection(await open.Resolve(url, default));
        var results = directory.CreateSubdirectory("results").FullName;
        foreach (var selection in new[] { hlsCourse, new Selection(catalog) })
        {
            var preflight = await Preflight.Check(selection, results, sites, workspace, default);
            var task = preflight.Ready.Single().Output;
            workspace.Data.Jobs.Add(new Job
            {
                Site = task.File.Site, Source = selection.Catalog.Source, Title = selection.Catalog.Title,
                Directory = results, Files = [new Entry(task)]
            });
        }
        workspace.Data.Parallel = 1;
        workspace.Save();
        var reloaded = new Workspace(new WorkspaceFile(data), new OutputStorage());
        var next = new DownloadQueue(sites, reloaded, new TemporaryCleanup(reloaded, new TemporaryDirectory()));
        // 与桌面宿主一样串行读写队列，避免轮询落在释放运行占用与登记清理之间。
        var scheduler = new ConcurrentExclusiveSchedulerPair();
        try
        {
            await Task.Factory.StartNew(async () =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                while (!next.Idle || next.Jobs.Any(j => j.State == Status.Waiting))
                {
                    if (next.Idle) next.Pump();
                    await Task.Delay(50, timeout.Token);
                }
            }, CancellationToken.None, TaskCreationOptions.None, scheduler.ExclusiveScheduler).Unwrap();
        }
        finally { scheduler.Complete(); }
        foreach (var job in next.Jobs.Where(j => j.Finished == null))
            Console.WriteLine($"{job.Site} {job.State} {job.Files[0].Error}");
        Check(next.Jobs.Count == 2 && next.Jobs.All(j => j.Finished != null && File.Exists(j.Files[0].Output.Path)),
            "两站混合预检、工作区重开、公开课仅 HLS 与队列发布");
        var saved = File.ReadAllText(data.Location("workspace.json"));
        Check(!saved.Contains("renewed") && !saved.Contains("netease.com") && !saved.Contains("study-demo"),
            "会话和临时媒体地址不进入快照");
        foreach (var job in next.Jobs)
        {
            var input = resolver.Prepare(job.Source, job.Site, job.Files.Select(f => f.Output)).Single();
            Check(await resolver.Resolve(input, default) is ResolvedInput history &&
                history.Catalog.Root.Walk().Single(n => n.Id == history.Catalog.Focus).File!.Reference == job.Files[0].Output.File,
                "历史重开定位原目标 " + job.Site);
        }
    }
    else Console.WriteLine("SKIP 未配置媒体工具");
    openAuth.Logout();
    Check(openAuth.Account == null && !File.Exists(data.Location("open163.session")) &&
        await studyAuth.Validate(default), "退出公开课不影响云课堂");
}
finally { directory.Delete(true); }

sealed class Meter(Action<Transfer>? action = null) : IProgress<Transfer>
{
    public void Report(Transfer t) => action?.Invoke(t);
}

sealed class Browser(string name, CancellationTokenSource? cancel = null) : IProgress<LoginStep>, ILoginBrowser
{
    public void Report(LoginStep value)
    {
        value.Web!.Attach(this);
        cancel?.Cancel();
    }
    public Task<CookieContainer> Session(Uri[] addresses, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var jar = new CookieContainer();
        jar.Add(new Cookie("demo", name + "-demo", "/", ".163.com")
            { Secure = true, HttpOnly = true, Expires = DateTime.UtcNow.AddDays(1) });
        return Task.FromResult(jar);
    }
    public Task WaitForCheck(CancellationToken token) => throw new Exception("身份复验未成功");
}

sealed class Responses : HttpMessageHandler
{
    public bool Rotate, HlsOnly;
    private string expected = "demo=open-demo";
    public int Signatures;
    public bool Deny, IgnoreRange, Resumed, Protected, Reused, NewVersion;
    public byte[] Mp4 = [], Ts = [];
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var uri = request.RequestUri!;
        string cookie = request.Headers.TryGetValues("Cookie", out var values) ? values.Single() : "";
        HttpResponseMessage Text(string text) => new(HttpStatusCode.OK)
            { Content = new StringContent(text), RequestMessage = request };
        if (uri.Host == "c.open.163.com")
        {
            if (cookie != expected || Deny)
                return Text("""{"code":401}""");
            if (uri.AbsolutePath.Contains("loginStatus"))
                return Text("""{"code":200,"userName":"u","nickName":"公开用户"}""");
            if (HlsOnly)
                return Text("""{"code":200,"data":{"title":"公开课","videoList":[{"mid":"B","plid":"A","title":"视频","mLength":4,"m3u8SdUrl":"https://flv0.bn.netease.com/path/test.m3u8"}]}}""");
            var result = Text("""
                {"code":200,"data":{"title":"示例","videoList":[
                {"mid":"A","plid":"A","title":"同名"},
                {"mid":"B","plid":"A","title":"同名","mLength":2,"mp4SdUrl":"https://flv0.bn.netease.com/test.mp4","mp4SdSize":321,
                "mp4ShdUrl":"https://flv0.bn.netease.com/high.mp4","mp4ShdSize":987}]}}
                """);
            if (Rotate)
            {
                Rotate = false;
                expected = "demo=renewed";
                result.Headers.Add("Set-Cookie", expected + "; Domain=.163.com; Path=/; Secure; HttpOnly; Max-Age=600");
            }
            return result;
        }
        if (uri.Host is "study.163.com" or "vod.study.163.com")
        {
            if (cookie != "demo=study-demo") throw new Exception("站点身份串用");
            if (uri.AbsolutePath == "/")
                return Text("""window.webUser={"id":123,"nickName":"云课堂用户"};""");
            var form = await request.Content!.ReadAsStringAsync(token);
            if (uri.AbsolutePath.EndsWith("Detail.dwr"))
                return Text("""
                    s8.chapterDtos=s1;s8.id=100;s8.name="第一门";s1[0]=s2;s2.courseId=100;s2.id=66;s2.lessonDtos=s9;
                    s9[0]=s4;s9[1]=s3;s3.type=2;s3.lessonName="A;\"\u4e2d文";s3.chapterId=66;s3.id=2;s4.type=3;
                    dwr.engine._remoteHandleCallback('1','0',{courseDto:s8});
                    """);
            if (uri.AbsolutePath.EndsWith("Info.dwr"))
            {
                if (!form.Contains("c0-param0=string:2")) throw new Exception("课时错误");
                Signatures++;
                return Text("""s1.videoId=9;s1.signature="a+b=";s1.duration=4;s0.learnable=true;dwr.engine._remoteHandleCallback();""");
            }
            if (!form.Contains("signature=a%2Bb%3D") || !form.Contains("clientType=3")) throw new Exception("签名错误");
            return Text("""
                {"code":0,"result":{"videos":[{"quality":3,"format":"hls","e":true,"videoUrl":"https://localhost/protected"},
                {"quality":1,"format":"hls","e":false,"secondaryEncrypt":"False","videoUrl":"https://edu-video.stu.126.net/path/test.m3u8"}]}}
                """);
        }
        if (cookie != "") throw new Exception("媒体请求携带了站点身份");
        if (uri.AbsolutePath.EndsWith(".m3u8"))
            return Text("#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:" + (NewVersion ? 1 : 0)
                + "\n" + (Protected ? "#EXT-X-KEY:METHOD=AES-128\n" : "") + "#EXTINF:2,\na.ts\n#EXTINF:2,\n/b.ts\n#EXT-X-ENDLIST\n");
        var bytes = uri.AbsolutePath switch
        {
            "/test.mp4" => Mp4,
            "/path/a.ts" or "/b.ts" => Ts,
            _ => throw new Exception("请求了错误的媒体地址")
        };
        if (IgnoreRange) return Text("unexpected");
        var range = request.Headers.Range!.Ranges.Single();
        var start = (int)range.From!.Value;
        var size = (int)(range.To ?? (bytes.Length - 1)) + 1 - start;
        Resumed |= start > 0;
        Reused |= size == 1 && uri.AbsolutePath.EndsWith("a.ts");
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            { Content = new ByteArrayContent(bytes,start,size), RequestMessage = request };
        response.Headers.ETag = new("\"strong\"");
        response.Content.Headers.ContentRange = new(start,start+size-1,bytes.Length);
        return response;
    }
}
