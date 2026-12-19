#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Providers.Bimsa;

static void Check(bool valid, string message)
{
    if (!valid) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}

static async Task Fails<T>(Func<Task> run, string message) where T : Exception
{
    try { await run(); }
    catch (T) { Check(true, message); return; }
    throw new Exception(message);
}

var folder = Directory.CreateTempSubdirectory("shiliu-bimsa-");
try
{
    const string page = "https://bimsa.net/bimsavideo.html?id=52716.mp4";
    const string direct = "https://bimsa.net/class/postVideo.php?id=52716.mp4";
    var data = new LocalData(folder.FullName);
    var workspace = new Workspace(data);
    var bin = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR") ?? LocalData.Default().Location("tools/8.1.2");
    workspace.Data.MediaToolDirectory = bin;
    var handler = new Responses();
    var budget = new Budget();
    using var client = new BimsaClient(budget, handler);
    var site = new BimsaSite(client, new MediaTools(data, workspace));
    var sites = new Sites([site], [], new InputRouting(WebInputs.Candidates));
    var resolver = new InputResolver(sites);
    Check(resolver.Prepare($"讲座 {page}，{direct}。").Select(r => r.Source.Site).SequenceEqual(["bimsa","bimsa"])
        && !site.Matches(page.Replace(".net", ".net.evil.org")) && !site.Matches(page.Replace("://", "://x@"))
        && !site.Matches(page + "&id=1") && !site.Matches(page.Replace(".mp4", ".pdf"))
        && !site.Matches("https://bimsa.net/activity/AI-MatRes/"), "只认领官网单讲，支持分享文案");
    var catalog = await site.Resolve(page, default);
    Check((await site.Resolve(direct, default)).Key == catalog.Key && catalog.Source == page
        && (await site.Resolve(page[..^4], default)).Key == catalog.Key
        && catalog.Title == "2025-06-20 当前讲次", "三种入口规范化，精确匹配 cid");
    var selection = new Selection(catalog);
    var file = catalog.Root.File!;
    var result = await Preflight.Check(selection, folder.FullName, sites, workspace, default);
    var output = result.Ready.Single().Output;
    Check(output.File == new ResourceRef("bimsa", "v1:video:52716") && output.Options == new Options()
        && result.RequiredBytes == handler.Video.Length && output.Path.EndsWith(".mp4")
        && budget.Bytes == handler.Sent && !budget.Busy, "单文件预检与共享预算");

    const string note = "https://bimsa.net/doc/notes/52716.pdf";
    var pdf = await site.Resolve(note + "?id=0.8247698998705896", default);
    Check(pdf.Source == note && (await site.Resolve(note, default)).Key == pdf.Key
        && pdf.Key != catalog.Key && pdf.Root.File!.Reference == new ResourceRef(site.Id, "v1:note:52716.pdf")
        && !site.Matches(note + "?token=private") && !site.Matches(note.Replace("/notes/", "/notes/p/"))
        && !site.Matches(note + ".exe"), "课件去除随机参数，拒绝受限路径，与同一讲视频分开判重");
    Check(resolver.Prepare($"{page}\n{note}?id=0.8247698998705896").Select(x => x.Source.Site)
        .SequenceEqual(["bimsa", "bimsa"]), "同一讲的视频和课件可分行输入");
    var slides = await site.Resolve(note.Replace(".pdf", ".pptx"), default);
    handler.Status = HttpStatusCode.Forbidden;
    workspace.Data.MediaToolDirectory = data.Location("missing-tools");
    var documents = new Node("lecture", "一讲") { Children = { pdf.Root, slides.Root } };
    var docs = await Preflight.Check(new(new Catalog("bimsa", "讲义", note, null, documents, null,
        ["lecture"], [], [])), folder.FullName, sites, workspace, default);
    Check(docs.Ready.Count == 2 && docs.RequiredBytes == handler.Pdf.Length + handler.Slides.Length
        && docs.LoginSites.Count == 0, "视频不可访问时同讲两种课件独立预检");
    var document = docs.Ready.Single(x => x.Output.Path.EndsWith(".pdf")).Output;
    var presentation = docs.Ready.Single(x => x.Output.Path.EndsWith(".pptx")).Output;
    Task Save(Output target) => site.Download(target, folder.FullName, true, new Meter(), default);
    await Save(document);
    await Save(presentation);
    Check(File.ReadAllBytes(document.Path).SequenceEqual(handler.Pdf)
        && File.ReadAllBytes(presentation.Path).SequenceEqual(handler.Slides)
        && handler.Sent == budget.Bytes && !budget.Busy, "课件直接下载，保留原字节，无需登录或媒体工具");
    await Fails<InvalidDataException>(() => Save(document with { Path = presentation.Path }), "课件不能跨后缀保存");
    handler.Pdf = "%PDF-1.7\nincomplete"u8.ToArray();
    await Fails<InvalidDataException>(() => Save(document), "拒绝缺少尾标记的 PDF");
    handler.Pdf = "<html>denied</html>"u8.ToArray();
    await Fails<InvalidDataException>(() => site.Inspect(pdf.Root.File!, new(), default), "拒绝伪装成课件的网页");
    handler.Slides = Responses.Zip(false);
    await Fails<InvalidDataException>(() => Save(presentation), "拒绝普通 ZIP 冒充 PPTX");
    handler.Status = HttpStatusCode.OK;
    workspace.Data.MediaToolDirectory = bin;
    foreach (var bad in new[] { "cid = 4;", "source.src = other;", "list = [];", "list = [invalid];" })
    {
        handler.Page = string.Join('\n', Responses.Html.Split('\n').Select(l => l.StartsWith(bad.Split(' ')[0]) ? bad : l));
        await Fails<InvalidDataException>(() => site.Resolve(page, default), "拒绝失配或失效页面 " + bad);
    }
    handler.Page = Responses.Html.Replace("52716.mp4", "52717.mp4");
    await Fails<InvalidDataException>(() => site.Inspect(file, new(), default), "预检复查文件标识");
    handler.Page = Responses.Html.Replace("\"42\"", "\"52716\"");
    await Fails<InvalidDataException>(() => site.Resolve(page, default), "拒绝重复讲次标识");
    handler.Page = Responses.Html.Replace("\"52716.mp4\"", "\"52716.mp4\",\"Video Public\":\"0\"");
    await Fails<InvalidDataException>(() => site.Resolve(page, default), "拒绝明确标为非公开的视频");
    handler.Page = Responses.Html;
    handler.WrongRange = true;
    await Fails<InvalidDataException>(() => site.Inspect(file, new(), default), "预检拒绝起点不匹配的区间");
    handler.WrongRange = false;
    handler.Status = HttpStatusCode.Forbidden;
    Check(await resolver.Resolve(resolver.Prepare(page).Single(), default) is InputFailure { LoginSite: null },
        "访客无权时不触发登录");
    handler.Status = HttpStatusCode.Redirect;
    await Fails<InvalidDataException>(() => site.Resolve(page, default), "不跟随陌生跳转");
    handler.Status = HttpStatusCode.OK;
    handler.Video = Encoding.UTF8.GetBytes("<html>login required</html>");
    await Fails<InvalidDataException>(() => site.Inspect(file, new(), default), "拒绝伪装成视频的 HTML");
    await Fails<InvalidDataException>(() => site.Inspect(file, new(Media: new()), default), "拒绝不适用的规格");
    Task Download(bool restart = false, IProgress<Transfer>? progress = null, CancellationToken ct = default) =>
        site.Download(output, folder.FullName, restart, progress ?? new Meter(), ct);
    await Fails<InvalidDataException>(() => site.Download(output with { Path = output.Path + ".mkv" },
        folder.FullName, false, new Meter(), default), "执行时复查后缀");

    if (!MediaTools.HasPair(bin)) throw new Exception("请设置 SHILIU_FFMPEG_DIR");
    var sample = data.Location("sample.mp4");
    var config = new ProcessStartInfo(Path.Combine(bin, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"))
        { UseShellExecute = false, CreateNoWindow = true };
    foreach (var arg in new[] { "-v","error","-f","lavfi","-i","testsrc2=size=320x180:rate=25",
        "-f","lavfi","-i","sine=frequency=440","-t","1","-c:v","libx264","-preset","ultrafast",
        "-c:a","aac",sample }) config.ArgumentList.Add(arg);
    using var process = Process.Start(config)!;
    await process.WaitForExitAsync();
    handler.Video = File.ReadAllBytes(sample);
    handler.Page = Responses.Html.Replace("52716.mp4", "52716.mkv");
    await Fails<InvalidDataException>(() => Download(), "下载前再次核对官网播放源");
    handler.Page = Responses.Html;
    handler.Extra = 50;
    await Fails<InvalidDataException>(() => Download(), "传输截断不发布");
    handler.Extra = 0;
    using var stop = new CancellationTokenSource();
    await Fails<OperationCanceledException>(() => Download(true, new Meter(p =>
    {
        if (p.Received > 0 && p.Recovery == Recovery.Restart) stop.Cancel();
    }), stop.Token), "暂停单连接传输");
    var partial = new FileInfo(output.Path).Length;
    await Fails<RestartRequired>(() => Download(), "无版本断点须确认重下");
    Check(partial > 0 && new FileInfo(output.Path).Length == partial, "未确认时保留断点");
    await Download(true);
    Check(File.ReadAllBytes(output.Path).SequenceEqual(handler.Video) && !budget.Busy,
        "确认后完整重下，真实 FFprobe 校验，原字节不变");
    handler.Video = handler.Video[..24];
    await Fails<InvalidDataException>(() => Download(true), "仅有文件头不能通过媒体校验");
}
finally { folder.Delete(true); }

sealed class Meter(Action<Transfer>? callback = null) : IProgress<Transfer>
{
    public void Report(Transfer value) => callback?.Invoke(value);
}

sealed class Budget : ITransferBudget, IDisposable
{
    public int MiB => 0;
    public long Bytes;
    public bool Busy;
    public Task<IDisposable> Acquire(string host, CancellationToken ct)
    {
        if (Busy || host != "bimsa.net") throw new Exception("响应未释放或主机不符");
        Busy = true;
        return Task.FromResult<IDisposable>(this);
    }
    public Task Wait(int bytes, CancellationToken ct)
    {
        if (!Busy) throw new Exception("未申请配额");
        Bytes += bytes;
        return Task.CompletedTask;
    }
    public void Dispose() => Busy = false;
}

sealed class Responses : HttpMessageHandler
{
    public const string Html = """
        source.src = "/class/postVideo.php?id="+ido;//"/video/"+ido;
        cid = 52716;
        list = [{"ID":"42","Video":"42.mp4"},{"ID":"52716","Date":"2025-06-20","Title":"当前讲次","Video":"52716.mp4"}];
        """;
    public string Page = Html;
    public HttpStatusCode Status = HttpStatusCode.OK;
    public byte[] Video = "....ftypmp42...."u8.ToArray();
    public byte[] Pdf = "%PDF-1.7\nsample\n%%EOF\n"u8.ToArray();
    public byte[] Slides = Zip(true);
    public static byte[] Zip(bool slides)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            using (var file = zip.CreateEntry("[Content_Types].xml").Open()) file.Write("<Types/>"u8);
            if (slides)
            {
                using var file = zip.CreateEntry("ppt/presentation.xml").Open();
                file.Write("<presentation/>"u8);
            }
        }
        return buffer.ToArray();
    }
    public int Extra;
    public bool WrongRange;
    public long Sent;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Method != HttpMethod.Get || request.Headers.Contains("Cookie") || request.Headers.Authorization != null)
            throw new Exception("只允许匿名 GET");
        var response = new HttpResponseMessage(Status);
        switch (request.RequestUri!.AbsoluteUri)
        {
            case "https://bimsa.net/bimsavideo.html?id=52716.mp4":
                response.Content = new StringContent(Page);
                break;
            case "https://bimsa.net/doc/notes/52716.pdf":
                FileResponse(Pdf, "application/pdf");
                break;
            case "https://bimsa.net/doc/notes/52716.pptx":
                FileResponse(Slides, "application/octet-stream");
                break;
            case "https://bimsa.net/class/postVideo.php?id=52716.mp4":
                FileResponse(Video, "video/*");
                break;
            default: throw new Exception("出现未预期的地址");
        }
        Sent += response.Content.Headers.ContentLength!.Value;
        return Task.FromResult(response);

        void FileResponse(byte[] bytes, string mime)
        {
            bool probe = request.Headers.Range?.ToString() == "bytes=0-11";
            response.StatusCode = probe ? HttpStatusCode.PartialContent : HttpStatusCode.OK;
            response.Content = new ByteArrayContent(probe ? bytes[..12] : bytes);
            response.Content.Headers.ContentType = new(mime);
            if (probe) response.Content.Headers.ContentRange = WrongRange
                ? new(1, 12, bytes.Length) : new(0, 11, bytes.Length);
            else response.Content.Headers.ContentLength = bytes.Length + Extra;
        }
    }
}
