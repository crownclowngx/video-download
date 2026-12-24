#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Providers.Xiaohongshu;

var dir = Directory.CreateTempSubdirectory("shiliu-xhs-offline-");
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
var ct = deadline.Token;
try
{
    var local = new LocalData(dir.FullName);
    var workspace = new Workspace(new WorkspaceFile(local), new OutputStorage());
    var tools = workspace.Data.MediaToolDirectory = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
        ?? LocalData.Default().Location("tools/8.1.2");
    var budget = new Bandwidth();
    using var server = new Fixture();
    using var links = new XiaohongshuLinks(budget, server);
    var account = new XiaohongshuAccount(local, server, links, _ =>
    {
        var jar = new CookieContainer();
        foreach (var name in new[] { "web_session", "ignored" })
            jar.Add(new Cookie(name, "fixture-secret", "/", "www.xiaohongshu.com") { Expires = DateTime.UtcNow.AddHours(1) });
        return Task.FromResult(jar);
    });
    using var site = new XiaohongshuSite(links, account, new MediaExtractor(server), budget,
        new(local, workspace.Preferences), workspace.Storage, server);
    var sites = new Sites([site], [account], new(WebInputs.Candidates, Specialized: [site.Id]));
    var resolver = new InputResolver(sites);
    const string shortUrl = "http://xhslink.com/a/abcdefg";
    var inputs = resolver.Prepare("分享视频 " + shortUrl + "！\n" + Fixture.Long + "\n" + shortUrl);
    Check(inputs.Length == 2 && inputs.All(x => x.Source.Site == site.Id) && server.Requests == 0, "本地分享提取与去重");
    foreach (var bad in new[] { "https://www.xiaohongshu.com.evil.org/explore/" + Fixture.Id,
        "https://user@xhslink.com/a/abcdefg", "https://xhslink.com:8888/a/abcdefg", "https://www.xiaohongshu.com/user/profile/" + Fixture.Id })
        Check(!site.Matches(bad), "拒绝错误入口");
    server.Fault = "redirect";
    Check(await resolver.Resolve(inputs[0], ct) is InputFailure && server.Items == 0, "短链跳转越界");
    server.Fault = "restricted";
    Check(await resolver.Resolve(inputs[0], ct) is InputFailure { LoginSite: XiaohongshuSite.SiteId }, "访客登录引导");
    server.Fault = "";
    await account.Login(new Progress<LoginStep>(), ct);
    var session = local.Location("xiaohongshu.session");
    Check(!Encoding.UTF8.GetString(File.ReadAllBytes(session)).Contains("fixture-secret"), "本机加密");
    var restored = new XiaohongshuAccount(local, server, links);
    Check(restored.Account == "等待官网复验" && await restored.Validate(ct), "重启复验");
    server.Fault = "restricted";
    Check(await resolver.Resolve(inputs[0], ct) is InputFailure { LoginSite: null }, "登录后无权不循环");
    server.Fault = "";
    var catalog = await site.Resolve(shortUrl, ct);
    Check(server.Signed && catalog.Source == Fixture.Canonical && catalog.Key == (await site.Resolve(Fixture.Long, ct)).Key,
        "带身份解析，规范入口不含访问参数");
    server.Fault = "expired-session";
    Check(await resolver.Resolve(inputs[1], ct) is ResolvedInput && account.Account == null && !server.Signed,
        "复验明确过期后公开内容仍可访问");
    server.Fault = "";
    await account.Login(new Progress<LoginStep>(), ct);
    account.Logout();
    Check(!File.Exists(session) && !await account.Validate(ct), "退出清理");
    foreach (var fault in new[] { "wrong-id", "direct", "foreign", "protected", "not_video", "unavailable" })
    {
        server.Fault = fault;
        Check(await resolver.Resolve(inputs[1], ct) is InputFailure { LoginSite: null }, "拒绝 " + fault);
    }
    server.Fault = "";
    var source = local.Location("fixture.mp4");
    using (var p = Process.Start(new ProcessStartInfo(Path.Combine(tools, "ffmpeg.exe")) {
        UseShellExecute = false, CreateNoWindow = true,
        ArgumentList = { "-nostdin", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=360x640:rate=24:duration=4",
            "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "4", "-c:v", "libx264", "-c:a", "aac", source }
    })!)
    {
        await p.WaitForExitAsync(ct);
        Check(p.ExitCode == 0, "本地点播夹具");
    }
    server.Content = await File.ReadAllBytesAsync(source, ct);
    catalog = await site.Resolve(Fixture.Long, ct);
    var selection = new Selection(catalog);
    var options = selection.For(catalog.Root);
    var info = await site.Inspect(catalog.Root.File!, options, ct);
    Check(!server.Signed && server.HasContext && info.Media!.Qualities!.Single().Limit == 360, "访客复查与竖屏短边画质");
    Check((await site.Inspect(catalog.Root.File!, options with { Media = options.Media! with { QualityLimit = 240 } }, ct))
        .Access == Access.Denied, "不得超出画质上限");
    var plan = await Preflight.Check(selection, dir.FullName, sites, workspace, ct);
    Check(plan.Ready.Count == 1 && plan.KnownBytes == server.Content.Length, "成品预检");
    var work = Directory.CreateDirectory(local.Location("work")).FullName;
    var output = plan.Ready.Single().Output with { Path = Path.Combine(work, "finished.mp4") };
    using var cancel = new CancellationTokenSource();
    try { await site.Download(output, work, false, new Stop(cancel), cancel.Token); throw new Exception("取消未生效"); }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    server.Version++;
    try { await site.Download(output, work, false, new Progress<Transfer>(), ct); throw new Exception("版本变化未拦截"); }
    catch (RestartRequired) { }
    server.Version--;
    server.Fault = "expired";
    await site.Download(output, work, false, new Progress<Transfer>(), ct);
    Check(server.Resumed && server.Fault == "" && File.Exists(output.Path), "刷新、断点恢复与本地音视频校验");
    Check(!File.ReadAllText(Path.Combine(work, "primary.mp4.json")).Contains("fixture-secret")
        && !JsonSerializer.Serialize(output).Contains("fixture-secret"), "断点和任务无临时地址");
}
finally { dir.Delete(true); }

static void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}

sealed class Stop(CancellationTokenSource cancel) : IProgress<Transfer>
{
    public void Report(Transfer value) { if (value.Received > 0) cancel.Cancel(); }
}

sealed class Fixture : HttpMessageHandler, IExtractionChannel
{
    public const string Id = "aaaaaaaaaaaaaaaaaaaaaaaa";
    public const string Canonical = "https://www.xiaohongshu.com/explore/" + Id;
    public const string Long = "https://www.xiaohongshu.com/discovery/item/" + Id + "?xsec_token=fixture-secret&share_id=ignored";
    public int Requests, Items, Version = 1;
    public string Fault = "";
    public bool Signed, HasContext, Resumed;
    public byte[] Content = new byte[12345];

    public Task<byte[]> Exchange(byte[] request, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(request);
        var root = json.RootElement;
        string op = root.GetProperty("op").GetString()!;
        Task<byte[]> Send(object response) => Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(response));
        Signed = root.TryGetProperty("session", out var rows);
        if (Signed && rows.EnumerateArray().Single().GetProperty("name").GetString() != "web_session") throw new Exception();
        if (Signed && Fault == "expired-session") return Send(new { version = 1, op, error = "restricted" });
        if (op == "identity" && Signed) return Send(new { version = 1, op, data = Id });
        if (Signed && root.GetProperty("expectedIdentity").GetString() != Id) throw new Exception();
        Items++;
        var page = root.GetProperty("page").GetString()!;
        if (page.Contains("ignored")) throw new Exception();
        HasContext = page.Contains("fixture-secret");
        if (Fault is "restricted" or "not_video" or "unavailable") return Send(new { version = 1, op, error = Fault });
        var host = Fault == "foreign" ? "other.example" : "sns-video-v3.xhscdn.com";
        return Send(new { version = 1, op, data = new { id = Fault == "wrong-id" ? "wrong" : Id, title = "笔记",
            duration = 4, state = "not_live", tracks = new[] { new {
                protocol = Fault == "direct" ? "https" : "xhs_primary_mp4", address = "https://" + host + "/a.mp4?s=fixture-secret",
                video = "h264", audio = "aac", width = 360, height = 640, bytes = Content.Length, @protected = Fault == "protected"
            } } } });
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests++;
        if (request.Headers.Contains("Cookie") || request.Headers.Authorization != null || request.RequestUri!.Scheme != "https")
            throw new Exception("不允许转发凭据");
        if (request.RequestUri.IdnHost == "xhslink.com")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect) {
                Headers = { Location = new Uri(Fault == "redirect" ? "https://example.org/" : Long) }
            });
        if (request.RequestUri.IdnHost != "sns-video-v3.xhscdn.com") throw new Exception();
        if (Fault == "expired") { Fault = ""; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)); }
        var range = request.Headers.Range!.Ranges.Single();
        int start = (int)range.From!.Value, end = (int)range.To!.Value;
        Resumed |= start > 0;
        var result = new HttpResponseMessage(HttpStatusCode.PartialContent) {
            Content = new ByteArrayContent(Content, start, end - start + 1)
        };
        result.Content.Headers.ContentRange = new(start, end, Content.Length);
        result.Headers.ETag = new($"\"v{Version}\"");
        return Task.FromResult(result);
    }
}
