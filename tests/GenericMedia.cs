#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Net;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;

static void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine("PASS " + name);
}

var calls = 0;
string answer = "127.0.0.1";
using var http = new HttpClient(new PublicMediaHandler((host,ct) =>
{
    calls++;
    return Task.FromResult(new[] { IPAddress.Parse(answer) });
}));
async Task Reject(string url, string? header = null)
{
    using var request = new HttpRequestMessage(HttpMethod.Get, url);
    if (header != null) request.Headers.TryAddWithoutValidation(header, "private-value");
    try { using var response = await http.SendAsync(request); }
    catch (HttpRequestException e) when (e.ToString().Contains("出站策略") && !e.ToString().Contains("private-value"))
    { return; }
    throw new Exception("未在连接前阻断");
}

const string link = "https://public.example/lesson/42";
foreach (string name in new[] { "Authorization", "Cookie", "Proxy-Authorization", "Referer", "Host" })
    await Reject(link, name);
await Reject("http://public.example/lesson");
await Reject("https://account@public.example/lesson");
await Reject("https://public.example:8080/lesson");
Check(calls == 0, "访客头、身份、协议与端口在 DNS 前阻断");
foreach (var value in new[] { "127.0.0.1", "10.0.0.7", "100.64.0.2", "169.254.1.2", "172.16.0.3",
    "192.168.1.5", "198.18.0.1", "203.0.113.1", "224.0.0.1", "::1", "fc00::1", "fe80::1",
    "::ffff:127.0.0.1","2001:db8::3", "2002:7f00:1::" })
{
    answer = value;
    await Reject(link);
}
Check(calls == 15, "相同域名的每次连接重新检查实际解析地址，危险目标未连接");

var folder = Directory.CreateTempSubdirectory("shiliu-routing-upgrade-");
try
{
    var data = new LocalData(folder.FullName);
    var old = new DocumentSite("guest",true);
    var initial = new Sites([old], [], new(WebInputs.Candidates, old.Id));
    var resolver = new InputResolver(initial);
    var request = resolver.Prepare(link).Single();
    var catalog = ((ResolvedInput)await resolver.Resolve(request, default)).Catalog;
    var workspace = new Workspace(new WorkspaceFile(data), new OutputStorage());
    var output = (await Preflight.Check(new Selection(catalog), folder.FullName, initial, workspace, default))
        .Ready.Single().Output;
    workspace.Data.Library.Add(new(catalog.Title, catalog.Source, null, catalog.Site));
    workspace.Data.Jobs.Add(new Job { Title = catalog.Title, Source = catalog.Source, Site = catalog.Site,
        Directory = folder.FullName, Files = [new(output) { State = Status.Paused }] });
    workspace.Save();
    var restored = new Workspace(new WorkspaceFile(data), new OutputStorage());
    var specific = new DocumentSite("campus",true);
    var disabled = new DocumentSite("guest", false);
    var updated = new Sites([disabled,specific], [],new(WebInputs.Candidates, disabled.Id, specific.Id));
    var after = new InputResolver(updated);
    var fresh = after.Prepare(link).Single();
    Check(fresh.Source.Site == specific.Id, "新粘贴由专属入口接管");
    var current = ((ResolvedInput)await after.Resolve(fresh,default)).Catalog;
    var newPlan = await Preflight.Check(new Selection(current), folder.FullName, updated, restored, default);
    Check(newPlan.Ready.Single().Output.File.Key == output.File.Key
        && newPlan.Ready.Single().Output.File != output.File && newPlan.Ready.Single().Output.File.Site == specific.Id,
        "同编号的新旧文件引用隔离，原任务不误拦专属预检");
    var saved = restored.Data.Library.Single();
    var job = restored.Data.Jobs.Single();
    foreach (var bound in new[] { request, after.Prepare(saved.Source, saved.Site).Single(),
        after.Prepare(job.Source,job.Site,[output]).Single() })
        Check(await after.Resolve(bound,default) is ResolvedInput { Catalog.Site: "guest" },
            "重试、收藏、历史仍按原入口");
    var q = new DownloadQueue(updated,restored,new TemporaryCleanup(restored, new TemporaryDirectory()));
    q.Pump();
    Check(job.State == Status.Paused, "手动暂停跨重启保留");
    q.Resume(job,Status.Paused);
    q.Pump();
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    while (!q.Idle || job.Finished == null) await Task.Delay(20,stop.Token);
    Check(File.ReadAllText(output.Path) == disabled.Id && specific.Downloads == 0 && disabled.Downloads == 1,
        "旧队列仍由原文件处理方发布，不调用新站点");
    var history = new Workspace(new WorkspaceFile(data), new OutputStorage()).Data.Jobs.Single();
    var retry = after.Prepare(history.Source,history.Site,[history.Files.Single().Output]).Single();
    Check(await after.Resolve(retry,default) is ResolvedInput { Catalog.Site: "guest" } completed
        && completed.Request.History!.Single() == output, "发布后重开历史保留旧处理方、路径和规格");
}
finally { folder.Delete(true); }

sealed class DocumentSite(string id,bool enabled) : ISite
{
    public string Id => id;
    public string Name => id;
    public int Downloads;
    public bool Matches(string input) => enabled && input.StartsWith("https://public.example/");
    public Task<Catalog> Resolve(string input,CancellationToken token) => Task.FromResult(new Catalog(
        Id,"讲义", input,null,new Node("item","讲义") { File = new(Id,"42","讲义","txt","42","份","handout") },
        "item",["item"],[],[]));
    public Task<Availability> Inspect(Resource file, Options options,CancellationToken token) =>
        Task.FromResult(new Availability(Bytes: 16));
    public Task Download(Output output,string work,bool allowRestart,IProgress<Transfer> progress,CancellationToken token)
    {
        Downloads++;
        return File.WriteAllTextAsync(output.Path,Id,token);
    }
}
