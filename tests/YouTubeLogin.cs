#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using Microsoft.Playwright;
using System.Net;
using System.Diagnostics;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Providers.YouTube;

// 不读取日常浏览环境。仅显式在线测试使用用户授权的拾流账号。
if (args is ["--offline"])
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    var temp = Directory.CreateTempSubdirectory("shiliu-yt-store-");
    try
    {
        var local = new LocalData(temp.FullName);
        using var offline = new ProcessChannel(_ => throw new Exception(), TimeSpan.FromSeconds(1));
        using var store = new YouTubeLogin(local, offline);
        var path = local.Location("youtube.session");
        foreach (var (name, days, valid) in new[] { ("OTHER", 1, false), ("SID", -1, false), ("SID", 1, true) })
        {
            var raw = JsonSerializer.SerializeToUtf8Bytes(new[] {
                new { Name = name, Value = "fixture", Until = DateTime.UtcNow.AddDays(days) } });
            File.WriteAllBytes(path, ProtectedData.Protect(raw, "Shiliu/YouTube/v1"u8.ToArray(),
                DataProtectionScope.CurrentUser));
            using (var first = new YouTubeAccount(store))
                if ((first.Account != null) != valid) throw new Exception("会话筛选失败");
            if (File.Exists(path) != valid) throw new Exception("会话保留范围错误");
            using var second = new YouTubeAccount(store);
            if (valid && second.Account != "等待官网复验") throw new Exception("重开时错误信任本地状态");
            second.Logout();
            if (File.Exists(path) || second.Account != null) throw new Exception("退出清理失败");
        }
        Console.WriteLine("PASS 临时密文存储、白名单、过期、重开待验与退出清理");
        await RotationChecks.Run(local);
    }
    finally { temp.Delete(true); }
    return;
}

if (args is ["--browser"])
{
    var dir = Directory.CreateTempSubdirectory("shiliu-yt-edge-");
    try
    {
        using var driver = await Playwright.CreateAsync();
        Task<IBrowserContext> OpenProfile() => driver.Chromium.LaunchPersistentContextAsync(dir.FullName,
            new() { Channel = "msedge", Headless = true, Offline = true, ChromiumSandbox = true,
                ServiceWorkers = ServiceWorkerPolicy.Block, Timeout = 20000 });
        const string home = "https://www.youtube.com/";
        await using (var context = await OpenProfile())
        {
            await context.AddCookiesAsync([new() { Name = "synthetic", Value = "fixture",
                Url = "https://accounts.google.com/" }]);
            if ((await context.CookiesAsync([home])).Count != 0)
                throw new Exception("跨站点数据未隔离");
            await context.AddCookiesAsync([new() { Name = "local-test", Value = "fixture", Url = home,
                Expires = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds() }]);
        }
        await using var reopened = await OpenProfile();
        if ((await reopened.CookiesAsync([home])).Single().Name != "local-test")
            throw new Exception("专属环境未保留合成的本站数据");
        Console.WriteLine("PASS 临时 Edge 离线交接、关闭后重开与跨站点数据隔离");
    }
    finally { dir.Delete(true); }
    return;
}

if (args is not (["--login"] or ["--check"] or ["--restricted"]))
    throw new Exception("用法 --offline | --browser | --login | --check | --restricted");

using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(9));
var token = stop.Token;
var data = LocalData.Default();
using var channel = new ProcessChannel(ExtractionTools.Default(data).Prepare,TimeSpan.FromSeconds(60));
using var login = new YouTubeLogin(data,channel);
using var account = new YouTubeAccount(login);
try
{
    if (args is ["--login"])
    {
        await account.Login(new Steps(),token);
        Console.WriteLine("PASS 官网确认身份");
    }
    if (!await account.Validate(token)) throw new InvalidOperationException("没有有效登录");
    Console.WriteLine("PASS 独立请求重新验证身份");
    var dir = Directory.CreateTempSubdirectory("shiliu-yt-signed-");
    try
    {
        var local = new LocalData(dir.FullName);
        var workspace = new Workspace(new WorkspaceFile(local), new OutputStorage());
        workspace.Data.MediaToolDirectory = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
            ?? data.Location("tools/8.1.2");
        var budget = new Bandwidth();
        using var transfer = YouTubeTransfer.Create(budget);
        var media = new MediaTools(local,workspace.Preferences);
        var extractor = new MediaExtractor(channel);
        var site = new YouTubeSite(extractor,transfer,media,workspace.Storage,account);
        var input = "https://www.youtube.com/watch?v=DTi8wZ1a1TA";
        if (args is ["--restricted"])
        {
            input = await PrivateLink(token);
            if (!site.Matches(input)) throw new InvalidDataException();
            var guest = new YouTubeSite(extractor,transfer,media,workspace.Storage);
            try
            {
                await guest.Resolve(input,token);
                Console.WriteLine("未证实权限限制，访客可解析");
                Environment.ExitCode = 2;
            }
            catch (ExtractionException e) when (e.Error == ExtractionError.Restricted)
            {
                Console.WriteLine("PASS 访客被明确拒绝");
            }
            catch (ExtractionException e) when (e.Error == ExtractionError.Challenge)
            {
                Console.WriteLine("访客触发人机验证，不能据此判定内容权限");
                Environment.ExitCode = 2;
            }
        }
        var catalog = await site.Resolve(input,token);
        Console.WriteLine("PASS 带身份解析");
        var plan = await Preflight.Check(new Selection(catalog),dir.FullName,new Sites([site],[account]),workspace,token);
        if (plan.Ready.Count != 1) throw new InvalidDataException("公开样本预检失败");
        var output = plan.Ready.Single().Output with { Path = local.Location("test.mp4") };
        await site.Download(output,dir.FullName,false,new Progress<Transfer>(),token);
        if (!await account.Validate(token)) throw new InvalidOperationException("身份失效");
        Console.WriteLine("PASS 带身份样本预检、分轨下载、封装及校验");
    }
    finally { dir.Delete(true); }
}
catch (Exception error)
{
    Console.Error.WriteLine(error is ExtractionException ? error.Message : error.GetType().Name);
    Environment.ExitCode = 1;
}

// 对话框的 stdout 仅通过匿名管道回给本进程。链接不经过命令行、宿主终端或测试日志。
static async Task<string> PrivateLink(CancellationToken token)
{
    const string dialog = """
        Add-Type -AssemblyName System.Windows.Forms
        $form = New-Object Windows.Forms.Form -Property @{Text='拾流 · YouTube 权限实测';Width=530;Height=180;StartPosition='CenterScreen';TopMost=$true}
        $label = New-Object Windows.Forms.Label -Property @{Left=18;Top=16;Width=480;Height=40;Text="请粘贴本人有权保存的受限视频链接。建议选择短片。`n将对比访客与已登录访问，测试成品在验证后删除。"}
        $box = New-Object Windows.Forms.TextBox -Property @{Left=18;Top=60;Width=460;MaxLength=4096;UseSystemPasswordChar=$true}
        $ok = New-Object Windows.Forms.Button -Property @{Text='开始验证';Left=370;Top=97;Width=108;Height=30;DialogResult='OK'}
        $form.Controls.AddRange(@($label,$box,$ok))
        $form.AcceptButton=$ok
        if ($form.ShowDialog() -eq 'OK') { [Console]::Write($box.Text.Trim()) }
        $form.Dispose()
        """;
    using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
        @"WindowsPowerShell\v1.0\powershell.exe"))
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        ArgumentList = { "-NoProfile", "-STA", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(dialog)) }
    })!;
    using var registration = token.Register(() => { if (!process.HasExited) process.Kill(); });
    var result = await process.StandardOutput.ReadToEndAsync(token);
    await process.WaitForExitAsync(token);
    return result;
}

sealed class Steps : IProgress<Transfer>, IProgress<LoginStep>
{
    public void Report(Transfer p) { }
    public void Report(LoginStep p) => Console.WriteLine(p.Message);
}

// 只使用临时目录、合成密文与固定响应。任何意外请求均失败。
sealed class RotationChecks : HttpMessageHandler, IExtractionChannel
{
    private const string Yes = "{\"LOGGED_IN\":true}";
    private const string No = "{\"LOGGED_IN\":false}";
    private readonly Queue<Func<Task<HttpResponseMessage>>> replies = new();
    private readonly List<string> sent = [];
    private int grants;
    private bool expectGuest;

    private static HttpResponseMessage Reply(string html, params string[] cookies)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html) };
        foreach (var header in cookies) response.Headers.TryAddWithoutValidation("Set-Cookie", header);
        return response;
    }

    private void Add(string html, params string[] cookies) => replies.Enqueue(() => Task.FromResult(Reply(html, cookies)));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri?.AbsoluteUri != "https://www.youtube.com/") throw new Exception("复验越界");
        sent.Add(request.Headers.GetValues("Cookie").Single());
        return replies.Dequeue()();
    }

    public Task<byte[]> Exchange(byte[] request, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(request);
        if (expectGuest)
        {
            if (doc.RootElement.TryGetProperty("session", out _)) throw new Exception("访客请求携带身份");
            return Task.FromResult("""{"version":1,"op":"item","error":"challenge"}"""u8.ToArray());
        }
        var items = doc.RootElement.GetProperty("session").EnumerateArray()
            .ToDictionary(x => x.GetProperty("name").GetString()!, x => x.GetProperty("value").GetString());
        if (items.Count != 2 || items["SID"] != "fixture-new" || items["HSID"] != "fixture-memory")
            throw new Exception("解析未使用新会话");
        grants++;
        return Task.FromResult("""{"version":1,"op":"item","error":"challenge"}"""u8.ToArray());
    }

    private static void Check(bool ok, string description)
    {
        if (!ok) throw new Exception(description);
        Console.WriteLine("PASS " + description);
    }

    private static async Task Reject<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new Exception("未拒绝异常响应");
    }

    public static async Task Run(LocalData data)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var path = data.Location("youtube.session");
        var raw = JsonSerializer.SerializeToUtf8Bytes(new[] {
            new { Name = "SID", Value = "fixture-old", Until = DateTime.UtcNow.AddDays(1) },
            new { Name = "SSID", Value = "fixture-delete", Until = DateTime.UtcNow.AddDays(1) }
        });
        var seed = ProtectedData.Protect(raw, "Shiliu/YouTube/v1"u8.ToArray(), DataProtectionScope.CurrentUser);
        File.WriteAllBytes(path, seed);
        var server = new RotationChecks();
        using var store = new YouTubeLogin(data, server, server);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var ct = stop.Token;
        using (var first = new YouTubeAccount(store))
        {
            server.Add(Yes, "SID=fixture-new; Path=/; Domain=.youtube.com; Secure; HttpOnly; Max-Age=7200; Expires=Thu, 01 Jan 1970 00:00:00 GMT",
                "SSID=gone; Max-Age=0; Path=/", "HSID=fixture-memory; Secure",
                "OTHER=fixture-denied; Max-Age=7200", "SID=fixture-denied; Domain=google.com",
                "SID=fixture-denied; Path=/watch", "__Secure-1PSID=fixture-denied; Path=/",
                "SID=fixture-denied; Max-Age=bad", "SID=fixture-denied; Partitioned; Secure");
            Check(await first.Validate(ct) && !File.ReadAllBytes(path).SequenceEqual(seed)
                && !Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains("fixture"), "仅持久化合规轮换项并保留加密");
            using var transfer = YouTubeTransfer.Create(new Bandwidth());
            var workspace = new Workspace(new WorkspaceFile(data), new OutputStorage());
            var site = new YouTubeSite(new MediaExtractor(server), transfer, new MediaTools(data, workspace.Preferences), workspace.Storage, first);
            for (var i = 0; i < 2; i++)
                await Reject<SitePauseRequired>(() => site.Resolve("https://www.youtube.com/watch?v=A_1-3456789", ct));
            Check(server.grants == 2 && server.sent.Count == 1 && first.Account != null, "解析使用轮换结果，短时复用且人机验证不注销");
        }
        using var restored = new YouTubeAccount(store);
        var rotated = File.ReadAllBytes(path);
        server.Add(No, "SID=; Max-Age=0");
        server.Add(Yes);
        var concurrent = await Task.WhenAll(restored.Validate(ct), restored.Validate(ct));
        Check(concurrent.All(x => x) && server.sent.Count == 3 && server.sent.Skip(1).All(x => x == "SID=fixture-new")
            && File.ReadAllBytes(path).SequenceEqual(rotated), "重开不带会话项或已删除项，单次否定后恢复，并发复验合并且不重复写盘");
        using (var cancel = new CancellationTokenSource())
        {
            server.Add(No, "SID=; Max-Age=0");
            var validating = restored.Validate(cancel.Token);
            cancel.Cancel();
            await Reject<OperationCanceledException>(() => validating);
            Check(restored.Account != null && File.ReadAllBytes(path).SequenceEqual(rotated),
                "两次确认之间取消，保留原账号和持久会话");
        }
        server.Add(No);
        server.replies.Enqueue(() => throw new HttpRequestException("fixture-private"));
        await Reject<HttpRequestException>(() => restored.Validate(ct));
        server.Add(Yes + No, "SID=fixture-denied");
        await Reject<InvalidDataException>(() => restored.Validate(ct));
        server.Add(No + "g-recaptcha");
        await Reject<ExtractionException>(() => restored.Validate(ct));
        Check(restored.Account == "需要官网确认" && File.ReadAllBytes(path).SequenceEqual(rotated),
            "二次复验断网、状态矛盾和人机验证都不改写或删除身份");
        server.Add(Yes, $"SID=fixture-again; Domain=youtube.com; Path=/; Expires={DateTimeOffset.UtcNow.AddDays(1):R}; Secure");
        Check(await restored.Validate(ct) && !File.ReadAllBytes(path).SequenceEqual(rotated),
            "运行中恢复网络后按官网 Expires 再次轮换");
        server.Add(Yes, "SID=fixture-temp; Max-Age=7200", "SID=fixture-again; Max-Age=3600");
        Check(await restored.Validate(ct), "同名更新按最终结果核对");
        server.replies.Enqueue(() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)));
        await Reject<HttpRequestException>(() => restored.Validate(ct));
        var logPath = data.Location("youtube-login.jsonl");
        using (File.Open(logPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            server.Add(Yes);
            Check(await restored.Validate(ct), "日志独占时不影响官网复验");
        }
        server.Add(No);
        server.Add(No);
        var beforeNegative = File.ReadAllBytes(path);
        using var active = new YouTubeAccount(store);
        server.expectGuest = true;
        using (var transfer = YouTubeTransfer.Create(new Bandwidth()))
        {
            var workspace = new Workspace(new WorkspaceFile(data), new OutputStorage());
            var site = new YouTubeSite(new MediaExtractor(server), transfer,
                new MediaTools(data, workspace.Preferences), workspace.Storage, active);
            await Reject<SitePauseRequired>(() => site.Resolve("https://www.youtube.com/watch?v=A_1-3456789", ct));
        }
        Check(active.Account == "需要官网确认" && !File.Exists(path)
            && File.ReadAllBytes(path + ".suspended").SequenceEqual(beforeNegative)
            && server.sent.TakeLast(2).All(x => x == "SID=fixture-again"),
            "连续否定后隔离原密文，停止发送授权");
        var events = File.ReadLines(logPath).Select(line => JsonNode.Parse(line)!).ToArray();
        var rotations = events.Where(x => (string?)x["reason"] == "Rotated").ToArray();
        Check((int?)rotations[0]["updates"] == 3 && (int?)rotations[0]["added"] == 1
            && (int?)rotations[0]["removed"] == 1 && (int?)rotations[0]["valueChanged"] == 1
            && (int?)rotations[^1]["updates"] == 2 && (int?)rotations[^1]["valueChanged"] == 0
            && (int?)rotations[^1]["expiryOnly"] == 1, "轮换按净变化区分新增、删除、换值和仅改期限");
        var challenges = events.Where(x => (string?)x["reason"] == "Challenge").ToArray();
        Check(challenges.Count(x => (string?)x["stage"] == "Extract" && (string?)x["access"] == "Signed") == 2
            && challenges.Any(x => (string?)x["stage"] == "Home" && (int?)x["http"] == 200)
            && events.Any(x => (string?)x["reason"] == "RateLimited" && (int?)x["http"] == 429),
            "区分官网验证、授权解析验证和 HTTP 限流");
        var chain = events.TakeLast(5).ToArray();
        Check(chain.Select(x => (string?)x["reason"]).SequenceEqual(
                ["Negative", "NegativeConfirmed", "ConfirmationRequired", "RecoveryDisabled", "Challenge"])
            && chain.All(x => (string?)x["operation"] == "Resolve" && (string?)x["mode"] == "Disabled"
                && (int?)x["sequence"] == (int)chain[0]["sequence"]!)
            && (int?)chain[0]["attempt"] == 1 && (int?)chain[1]["attempt"] == 2
            && (string?)chain[^1]["access"] == "Guest" && (string?)chain[^1]["stage"] == "Extract"
            && (long?)chain[^1]["elapsedMs"] >= 0, "同次请求串联双重否定、隔离、未启用恢复和访客人机验证");
        var profile = data.Location(Path.Combine("youtube-login", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(profile);
        File.WriteAllText(profile + ".retained", "");
        var unowned = Directory.CreateDirectory(data.Location("youtube-login/unrelated"));
        using (var quarantined = new YouTubeAccount(store))
        {
            Check(quarantined.Account == "需要官网确认" && !await quarantined.Validate(ct) && Directory.Exists(profile),
                "重启不复用隔离身份，保留专属浏览器供用户确认");
            quarantined.Logout();
            Check(quarantined.Account == null && !File.Exists(path + ".suspended") && !Directory.Exists(profile)
                && Directory.Exists(unowned.FullName), "主动退出清理隔离密文和应用标记的专属环境");
        }
        File.WriteAllBytes(path, seed);
        using var last = new YouTubeAccount(store);
        var late = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.replies.Enqueue(() => late.Task);
        var pending = last.Validate(ct);
        last.Logout();
        late.SetResult(Reply(Yes, "SID=fixture-late; Max-Age=7200"));
        await Reject<OperationCanceledException>(() => pending);
        Check(!File.Exists(path) && last.Account == null, "退出后迟到的轮换不能恢复账号");
        File.WriteAllBytes(path, [1, 2, 3]);
        using var damaged = new YouTubeAccount(store);
        var log = File.ReadAllText(data.Location("youtube-login.jsonl"));
        Check(damaged.Account == null && File.Exists(path) && !log.Contains("fixture") && !log.Contains("SID")
            && !log.Contains("LOGGED_IN") && !log.Contains("youtube.com") && !log.Contains("A_1-3456789")
            && new[] { "RestoreFailed", "LocalExpired", "Rotated", "Negative", "Verified", "ConfirmationRequired",
                "NetworkError", "Challenge", "Uncertain", "Logout" }.All(x => log.Contains(x)),
            "诊断区分读取失败、过期和复验结果，不含凭据、地址、页面或异常原文");
        File.AppendAllText(logPath, new string(' ', 256 * 1024));
        using var rolled = new YouTubeAccount(store);
        Check(File.Exists(logPath + ".previous") && File.ReadAllText(logPath).Contains("StoreOpened")
            && File.ReadAllText(logPath + ".previous").Contains("NegativeConfirmed"), "日志达到上限后仅滚动保留上期");
    }
}
