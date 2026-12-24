#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Net;
using System.Net.Http.Headers;
using VideoDownload.Core;
using VideoDownload.Manifests;
using VideoDownload.Infrastructure;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Providers.Pirsa;

static void Check(bool valid, string message)
{
    if (!valid) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}

static async Task Reject<T>(Func<Task> run, string message) where T : Exception
{
    try { await run(); }
    catch (T) { Check(true, message); return; }
    throw new Exception(message);
}

var folder = Directory.CreateTempSubdirectory("shiliu-pirsa-test-");
try
{
    const string page = "https://pirsa.org/05010000";
    const string pdf = "https://pdf.pirsa.org/files/05010000.pdf";
    var data = new LocalData(folder.FullName);
    var workspace = new Workspace(new WorkspaceFile(data), new OutputStorage());
    workspace.Data.MediaToolDirectory = data.Location("missing-tools");
    var handler = new Responses();
    var budget = new Budget();
    using var site = new PirsaSite(budget, new MediaTools(data, workspace.Preferences), handler);
    var sites = new Sites([site], [], new InputRouting(WebInputs.Candidates));
    var resolver = new InputResolver(sites);
    Check(resolver.Prepare($"讲座 {page}，课件 {pdf}。").Select(r => r.Source)
        .SequenceEqual([new SiteInput(site.Id, page), new SiteInput(site.Id, pdf)]), "分享文案分别识别单讲与课件");
    Check(!new[] { page + "1", page[..^1], page.Replace(".org", ".org.example"), page + "?token=secret",
        page.Replace("://", "://x@"), pdf + ".exe", pdf.Replace("/files/", "/"), "https://pirsa.org/C26031",
        "https://interimhd.pirsa.org/05010000.mp4" }.Any(site.Matches), "拒绝非公开入口、错误编号及播放器直链");

    var slides = await site.Resolve(pdf + "#page=2", default);
    var check = await Preflight.Check(new(slides), folder.FullName, sites, workspace, default);
    var output = check.Ready.Single().Output;
    Check(slides.Source == pdf && output.File == new ResourceRef("pirsa", "v1:pdf:05010000")
        && Path.GetFileName(output.Path) == "05010000.pdf" && check.KnownBytes == handler.Pdf.Length
        && budget.Hosts.SequenceEqual(["pdf.pirsa.org"]), "课件预检不依赖视频和媒体工具，保留前导零");
    Task Download(bool restart = false) => site.Download(output, folder.FullName, restart, new Meter(), default);
    await Download();
    Check(File.ReadAllBytes(output.Path).SequenceEqual(handler.Pdf), "按原字节下载 PDF");
    await Reject<RestartRequired>(() => Download(), "已有暂存时要求确认重下");
    handler.Pdf = "%PDF-1.7 truncated"u8.ToArray();
    await Reject<InvalidDataException>(() => Download(true), "拒绝缺少尾标记的 PDF");
    handler.Pdf = "<html>denied</html>"u8.ToArray();
    await Reject<InvalidDataException>(() => site.Inspect(slides.Root.File!, new(), default), "拒绝伪装成 PDF 的网页");
    handler.Missing = true;
    await Reject<InvalidDataException>(() => site.Inspect(slides.Root.File!, new(), default), "课件 404 单独报错");

    var talk = await site.Resolve(page + "/", default);
    var file = talk.Root.File!;
    var plan = await Preflight.Check(new(talk), folder.FullName, sites, workspace, default);
    Check(talk.Title == "QFT & Gravity" && talk.Source == page && talk.Key != slides.Key
        && plan.Ready.Single().Output.File == new ResourceRef("pirsa", "v1:video:05010000")
        && plan.KnownBytes == 100 && budget.Hosts.TakeLast(3).SequenceEqual(["pirsa.org","pirsa.org","interimhd.pirsa.org"]),
        "标题解码，视频单独判重，预检复读讲次并按主机计费");
    await Reject<InvalidDataException>(() => site.Inspect(file with { Extension = "pdf" }, new(), default), "拒绝后缀错配");
    await Reject<InvalidDataException>(() => site.Inspect(file, new(Media: new()), default), "拒绝转码选项");
    foreach (var bad in new[] { Responses.Html.Replace("05010000.mp4", "05010001.mp4"),
        Responses.Html.Replace("interimhd.", "other."), Responses.Html.Replace("scitalk_video_js", "ad"),
        Responses.Html.Replace("canonical", "other"), Responses.Html.Replace("source ", "a ") })
    {
        handler.Page = bad;
        var before = budget.Hosts.Count;
        await Reject<InvalidDataException>(() => site.Inspect(file, new(), default), "播放页变化后不猜测播放源");
        Check(budget.Hosts.Count == before + 1 && budget.Hosts.Last() == "pirsa.org", "未请求其他地址");
    }
    Check(await resolver.Resolve(resolver.Prepare(page).Single(), default) is InputFailure { LoginSite: null },
        "已认领的失败不触发登录");
    await Reject<OperationCanceledException>(() => site.Resolve(pdf, new(true)), "本地入口尊重取消");

    var shelf = new ManifestLibrary(new ManifestFiles(data));
    var path = data.Location("course.json");
    File.WriteAllText(path, """
        {"schemaVersion":1,"id":"catalog","title":"物理","items":[
          {"type":"group","id":"physics","title":"量子理论","children":[
            {"type":"group","id":"year","title":"2005","children":[
              {"type":"group","id":"course","title":"诠释","url":"https://pirsa.org/05010003","children":[
                {"type":"link","id":"web","title":"介绍","url":"https://pirsa.org/c05001",
                 "mainlandUrl":"https://www.bilibili.com/video/BV1xx411c7mD?p=2"},
                {"type":"group","id":"talk","title":"第一讲","children":[
                  {"type":"source","id":"video","title":"讲座","url":"https://pirsa.org/05010000"},
                  {"type":"source","id":"pdf","title":"课件","url":"https://pdf.pirsa.org/files/05010000.pdf"}]},
                {"type":"scheduled","id":"future","title":"待发布","date":"2027-01-01"}]},
              {"type":"source","id":"sibling","title":"另一门","url":"https://pirsa.org/05010002"}]}]}]}
        """);
    var entry = shelf.Open(path);
    var downloads = new ManifestDownloads(shelf, sites, resolver);
    sites.All.Add(downloads.Id, downloads);
    async Task<Catalog> Open(string id)
    {
        var target = entry.Document.Outline().Single(p => p.Node.Id == id).Node;
        var request = ManifestDownloads.Request(entry, target, false);
        return ((ResolvedInput)await resolver.Resolve(request, default)).Catalog;
    }
    var previous = budget.Hosts.Count;
    var course = await Open("course");
    var selected = new Selection(course);
    var all = selected.Plan(folder.FullName);
    var nested = Path.Combine(folder.FullName, "量子理论", "2005", "诠释", "第一讲");
    Check(all.Count == 2 && all[0].Output.Path == Path.Combine(nested, "讲座.mp4") &&
        all[1].Output.Path == Path.Combine(nested, "课件.pdf") &&
        new Selection(await Open("pdf")).Plan(folder.FullName).Single().Output == all[1].Output &&
        budget.Hosts.Count == previous, "列表与单文件离线选择保留完整清单路径，排除网页、排期与其他分支");
    handler.Page = Responses.Html;
    var partial = await Preflight.Check(selected, folder.FullName, sites, workspace, default);
    Check(partial.Ready.Single().Output.File == file.Reference && partial.Problems.Count == 1, "课件缺失只影响该文件");
    handler.Missing = false;
    handler.Pdf = "%PDF-1.7 sample\n%%EOF"u8.ToArray();
    selected.Enable(file.Kind, false);
    var report = await Preflight.Check(selected, folder.FullName, sites, workspace, default);
    var cleanup = new TemporaryCleanup(workspace, new TemporaryDirectory());
    var queue = new DownloadQueue(sites, workspace, cleanup);
    Check(report.Ready.Count == 1 && queue.CommitSelection(selected, report, folder.FullName) == QueueResult.Applied,
        "只选课件提交，一份清单对应一项任务");
    var job = queue.Jobs.Single();
    Check(job.Site == downloads.Id && job.Files.Single().Output.File.Site == site.Id &&
        !job.Source.Contains("https") && !job.Source.Contains(folder.FullName), "清单入口与文件处理方独立");
    queue.Pump();
    for (var i = 0; i < 500 && !queue.Idle; i++) await Task.Delay(10);
    Check(queue.Idle && File.ReadAllBytes(Path.Combine(nested, "课件.pdf")).SequenceEqual(handler.Pdf),
        "课件通过队列校验并按清单层级发布");
    shelf.Load();
    var history = resolver.Prepare(job.Source, job.Site, job.Files.Select(f => f.Output)).Single();
    Check(await resolver.Resolve(history, default) is ResolvedInput reopened && reopened.Catalog.Key == course.Key,
        "重启后按清单稳定入口重开");
    File.AppendAllText(path, " ");
    Check(await resolver.Resolve(history, default) is InputFailure, "来源变化后停止重开并要求重新选择");

    // 同一清单的四份课件同时占满下载总额和课件主机配额。
    workspace.Data.Parallel = 1;
    workspace.Data.FilesPerJob = 4;
    workspace.Data.RangesPerFile = 1;
    var network = new Bandwidth();
    workspace.Data.MaxDownloadConnections = workspace.Data.MaxConnectionsPerHost = 4;
    network.Configure(workspace.Data);
    string[] numbers = ["05010001", "05010002", "05010003", "05010004"];
    var blocked = new BlockedDownloads(numbers);
    using var parallel = new PirsaSite(network, new MediaTools(data, workspace.Preferences), blocked);
    sites.All[site.Id] = parallel;
    var batch = new Job { Site = downloads.Id, Source = job.Source, Title = "课件", Directory = folder.FullName,
        Files = [.. numbers.Select(number => new Entry(new(
            new(site.Id, "v1:pdf:" + number), Path.Combine(folder.FullName, number + ".pdf"), new())))] };
    workspace.Data.Jobs.Add(batch);
    queue.Pump();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        Check(batch.Files.All(f => f.State == Status.Running), "清单中的 PIRSA 文件可在同一任务并行调度");
        await blocked.AllStarted.Task.WaitAsync(deadline.Token);
        var current = await parallel.Resolve(page, deadline.Token);
        var video = await parallel.Inspect(current.Root.File!, new(), deadline.Token);
        var note = await parallel.Inspect(slides.Root.File!, new(), deadline.Token);
        Check(video.Bytes == 100 && note.Bytes == blocked.Pdf.Length && batch.Files.All(f => f.State == Status.Running),
            "四路下载未释放时仍能解析讲次、核对视频和同主机课件");
    }
    finally
    {
        // 控制台没有桌面同步上下文，依次放行以串行保存工作区。
        foreach (var item in batch.Files)
        {
            if (item.State != Status.Running) continue;
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged()
            {
                if (item.State != Status.Running && !cleanup.Busy) finished.TrySetResult();
            }
            queue.Changed += OnChanged;
            blocked.Release[Path.GetFileName(item.Output.Path)].TrySetResult();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            queue.Changed -= OnChanged;
        }
    }
    Check(queue.Idle && batch.Finished != null && batch.Files.All(f => f.State == Status.Completed
        && File.ReadAllBytes(f.Output.Path).SequenceEqual(blocked.Pdf)), "并行课件独立校验、发布与清理");
}
finally { folder.Delete(true); }

sealed class Meter : IProgress<Transfer> { public void Report(Transfer value) { } }
sealed class Budget : ITransferBudget, IDisposable
{
    public int MiB => 0;
    public readonly List<string> Hosts = [];
    private bool busy;
    public Task<IDisposable> Acquire(string host, CancellationToken ct, TransferPurpose purpose)
    {
        if (busy) throw new Exception("未释放上一响应");
        Hosts.Add(host);
        busy = true;
        return Task.FromResult<IDisposable>(this);
    }
    public Task Wait(int bytes, CancellationToken ct) => busy ? Task.CompletedTask : throw new Exception("缺少配额");
    public void Dispose() => busy = false;
}

sealed class BlockedDownloads(string[] numbers) : Responses
{
    public readonly Dictionary<string, TaskCompletionSource> Release = numbers.ToDictionary(n => n + ".pdf",
        _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    public readonly TaskCompletionSource AllStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int started;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri!.Host == "pdf.pirsa.org" && request.Headers.Range == null)
        {
            if (Interlocked.Increment(ref started) == Release.Count) AllStarted.TrySetResult();
            await Release[request.RequestUri.Segments.Last()].Task.WaitAsync(token);
        }
        return await base.SendAsync(request, token);
    }
}

class Responses : HttpMessageHandler
{
    public const string Html = """
        <link rel="canonical" href="https://pirsa.org/05010000"><title>QFT &amp; Gravity | PIRSA</title>
        <video-js id = scitalk_video_js>
            <source type="video/mp4" src="https://interimhd.pirsa.org/05010000.mp4"/>
        </video-js>
        """;
    public string Page = Html;
    public byte[] Pdf = "%PDF-1.7 sample\n%%EOF"u8.ToArray();
    public bool Missing;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri!.Host == "pirsa.org")
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(Page) });
        var pdf = request.RequestUri.Host == "pdf.pirsa.org";
        if (pdf && Missing) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        var bytes = pdf ? Pdf : "0000ftypisom"u8.ToArray();
        var probe = request.Headers.Range != null;
        var content = new ByteArrayContent(probe ? bytes[..12] : bytes);
        content.Headers.ContentType = new(pdf ? "application/pdf" : "video/mp4");
        if (probe) content.Headers.ContentRange = new ContentRangeHeaderValue(0, 11, pdf ? bytes.Length : 100);
        return Task.FromResult(new HttpResponseMessage(probe ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            { Content = content });
    }
}
