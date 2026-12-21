#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Net;
using System.Net.Http.Headers;
using VideoDownload.Core;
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
}
finally { folder.Delete(true); }

sealed class Meter : IProgress<Transfer> { public void Report(Transfer value) { } }
sealed class Budget : ITransferBudget, IDisposable
{
    public int MiB => 0;
    public readonly List<string> Hosts = [];
    private bool busy;
    public Task<IDisposable> Acquire(string host, CancellationToken ct)
    {
        if (busy) throw new Exception("未释放上一响应");
        Hosts.Add(host);
        busy = true;
        return Task.FromResult<IDisposable>(this);
    }
    public Task Wait(int bytes, CancellationToken ct) => busy ? Task.CompletedTask : throw new Exception("缺少配额");
    public void Dispose() => busy = false;
}

sealed class Responses : HttpMessageHandler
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
