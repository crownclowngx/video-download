#:project ../src/VideoDownload/VideoDownload.csproj
#:package Microsoft.Extensions.TimeProvider.Testing@10.0.0
#:property PublishAot=false
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Playwright;
using Microsoft.Extensions.Time.Testing;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Providers.YouTube;

// 所有场景使用临时目录、合成身份和离线响应。--browser 也只启动无网络的临时 Edge。
if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
if (args is ["--browser"]) await Scenario.Run("edge");
else if (args is [] or ["--offline"])
    await Task.WhenAll(new[] { "shared", "changed", "ambiguous", "missing", "challenge", "rate", "cooldown",
        "logout", "manual", "cancel", "disabled", "profile", "replay", "unbound", "denied", "repeat", "save",
        "online", "browser-mismatch", "rejected-again", "lost-binding", "bad-snapshot", "busy", "mode-change",
        "timer-repeat", "timer-restart", "timer-logout", "timer-manual", "timer-changed", "timer-profile",
        "timer-unbound", "timer-challenge", "timer-save", "timer-browser", "timer-dispose", "timer-extract",
        "download-expired", "download-challenge", "download-repeat", "download-changed", "download-rate",
        "download-first-challenge", "download-browser-challenge", "download-cancel" }
        .Select(Scenario.Run));
else throw new ArgumentException("用法 --offline | --browser");

sealed class Scenario : HttpMessageHandler, IYouTubeBrowser, IExtractionChannel
{
    private const string Home = "https://www.youtube.com/";
    private const string Yes = """ytcfg.set({"LOGGED_IN":true,"DATASYNC_ID":"123456789012||456789012345"});""";
    private const string No = """{"LOGGED_IN":false}""";
    private const string Page = Home + "playlist?list=PLdemo";
    private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int opens, grants;
    private string? downloadCase;
    private string answer = Yes;
    private bool failOnce, network, rate, guest, rejectAgain, busy, challenge;
    private YouTubeRecoveryMode mode;
    private string? browserIdentity;
    public Guid? Profile { get; set; } = Guid.NewGuid();
    public void Forget() => Profile = null;
    public void Recover() { }
    private static CookieContainer Jar(string value)
    {
        var jar = new CookieContainer();
        jar.Add(new System.Net.Cookie("SID", value, "/", "www.youtube.com")
            { Secure = true, Expires = DateTime.UtcNow.AddDays(1) });
        return jar;
    }
    public Task<CookieContainer> Open(CancellationToken ct) => Task.FromResult(Jar("private-old"));
    public async Task<(CookieContainer, string?)> Reopen(Guid profile, YouTubeRecoveryMode mode, CancellationToken ct)
    {
        Check(profile == Profile && mode == this.mode);
        Interlocked.Increment(ref opens);
        entered.TrySetResult();
        try { await resume.Task.WaitAsync(ct); }
        finally { stopped.TrySetResult(); }
        if (busy) throw new IOException("private-locked");
        return (Jar("private-new"), browserIdentity);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Check(request.RequestUri!.AbsoluteUri == Home);
        if (network) throw new HttpRequestException("private-error");
        if (rate) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) });
    }

    public Task<byte[]> Exchange(byte[] request, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(request);
        var root = doc.RootElement;
        var count = Interlocked.Increment(ref grants);
        if (downloadCase != null)
        {
            Check(root.GetProperty("op").GetString() == "item");
            var value = root.GetProperty("session").EnumerateArray().Single().GetProperty("value").GetString();
            Check(value == (opens == 0 ? "private-old" : "private-new"));
            if (downloadCase == "download-rate")
                return Task.FromResult("""{"version":1,"op":"item","error":"rate_limited"}"""u8.ToArray());
            if (downloadCase is "download-repeat" or "download-first-challenge" ||
                count == 1 && downloadCase is "download-challenge" or "download-browser-challenge")
                return Task.FromResult("""{"version":1,"op":"item","error":"challenge"}"""u8.ToArray());
            // 模拟成功的授权解析。单轨使站点在本地停止，不进入实际媒体传输。
            return Task.FromResult("""
                {"version":1,"op":"item","data":{"id":"abc12345678","title":"demo","state":"not_live",
                "duration":60,"tracks":[{"address":"https://example.org/demo","protocol":"https",
                "video":"none","audio":"aac","protected":false,"bytes":42}]}}
                """u8.ToArray());
        }
        if (guest) Check(!root.TryGetProperty("session", out _));
        else
        {
            var sid = root.GetProperty("session").EnumerateArray().Single().GetProperty("value").GetString();
            Check(sid == (challenge || failOnce && count == 1 ? "private-old" : "private-new"));
        }
        if (challenge) return Task.FromResult("""{"version":1,"op":"page","error":"challenge"}"""u8.ToArray());
        if (rejectAgain) answer = No;
        if (rejectAgain || failOnce && count == 1)
            return Task.FromResult("""{"version":1,"op":"page","error":"restricted"}"""u8.ToArray());
        return Task.FromResult("""{"version":1,"op":"page","data":{"title":"demo","items":[{"id":"abc12345678","title":"demo"}]}}"""u8.ToArray());
    }

    private static void Check(bool yes, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!yes) throw new Exception($"检查失败，行 {line}");
    }

    private static async Task Reject<T>(Task task) where T : Exception
    {
        try { await task; }
        catch (T) { return; }
        throw new Exception("应拒绝 " + typeof(T).Name);
    }

    public static async Task Run(string test)
    {
        var dir = Directory.CreateTempSubdirectory("shiliu-yt-recovery-");
        try
        {
            using var fixture = new Scenario();
            await fixture.Execute(test, new LocalData(dir.FullName));
            Console.WriteLine("PASS " + test);
        }
        catch (Exception e) { throw new Exception(test, e); }
        finally { dir.Delete(true); }
    }

    private async Task Execute(string test, LocalData data)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        var ct = timeout.Token;
        string path = data.Location("youtube.session"), binding = data.Location("youtube.recovery");
        string log = data.Location("youtube-login.jsonl");
        var workspace = new Workspace(new WorkspaceFile(data), new OutputStorage());
        using var transfer = YouTubeTransfer.Create(new Bandwidth());
        YouTubeSite Site(YouTubeAccount auth) => new(new MediaExtractor(this), transfer,
            new MediaTools(data, workspace.Preferences), workspace.Storage, auth, playlists: true);
        if (test.StartsWith("timer-") || test.StartsWith("download-"))
        {
            await Scheduled(test, data, Site, ct);
            var trace = File.ReadAllText(log);
            Check(!trace.Contains("private-") && !trace.Contains("123456789012") && !trace.Contains(Home));
            return;
        }
        mode = test is "online" or "browser-mismatch" ? YouTubeRecoveryMode.Online : YouTubeRecoveryMode.Offline;
        browserIdentity = test == "online" ? "123456789012||456789012345" : "123456789012||";
        using var first = new YouTubeLogin(data, this, this, this, mode);
        using (var auth = new YouTubeAccount(first))
        {
            if (test == "unbound") answer = """{"LOGGED_IN":true}""";
            await auth.Login(new Progress<LoginStep>(), ct);
            if (test == "unbound")
            {
                Check(!File.Exists(binding) && auth.Account == "已验证账号");
                return;
            }
            Check(!Encoding.UTF8.GetString(File.ReadAllBytes(binding)).Contains("123456789012"));
            if (test == "denied")
            {
                failOnce = true;
                try { await Site(auth).Resolve(Page, ct); throw new Exception("未拒绝单项"); }
                catch (Exception e) when (e.GetType().Name == "YouTubeDenied") { }
                Check(grants == 1 && opens == 0 && auth.Account == "已验证账号");
                return;
            }
            answer = No;
            if (test == "replay")
            {
                failOnce = true;
                var replay = Site(auth).Resolve(Page, ct);
                await entered.Task.WaitAsync(ct);
                answer = Yes;
                resume.SetResult();
                await replay;
                Check(opens == 1 && grants == 2);
                var rows = File.ReadLines(log).Select(line => JsonSerializer.Deserialize<JsonElement>(line))
                    .Where(x => x.TryGetProperty("operation", out var op) && op.GetString() == "Playlist").ToArray();
                Check(rows.Select(x => x.GetProperty("sequence").GetInt32()).Distinct().Count() == 1);
                Check(rows.Any(x => x.GetProperty("reason").GetString() == "BrowserReopened"
                    && x.GetProperty("mode").GetString() == "Offline" && x.GetProperty("elapsedMs").GetInt64() >= 0));
                Check(rows.Any(x => x.GetProperty("reason").GetString() == "Verified"
                    && x.GetProperty("stage").GetString() == "RecoveryHome"));
                Check(rows.Any(x => x.GetProperty("reason").GetString() == "Extracted"
                    && x.GetProperty("access").GetString() == "Signed" && x.GetProperty("attempt").GetInt32() == 2));
                return;
            }
            Check(!await auth.Validate(ct) && opens == 0 && !File.Exists(path) && File.Exists(path + ".suspended"));
        }

        if (test == "edge") await PrepareOfflineProfile(data);
        if (test == "bad-snapshot") File.WriteAllBytes(path + ".suspended", [0,1,2]);
        if (test == "lost-binding") File.WriteAllBytes(binding, [0,1,2]);
        using var store = new YouTubeLogin(data, this, this, test == "edge" ? null : this,
            test == "disabled" ? YouTubeRecoveryMode.Disabled : test == "mode-change" ? YouTubeRecoveryMode.Online : mode);
        using var account = new YouTubeAccount(store);
        var site = Site(account);
        Check(!await account.Validate(ct) && opens == 0);
        answer = Yes;
        if (test == "edge")
        {
            await site.Resolve(Page, ct);
            Check(grants == 1 && File.Exists(path));
            return;
        }
        if (test == "profile") Profile = Guid.NewGuid();
        if (test == "disabled")
        {
            guest = true;
            await site.Resolve(Page, ct);
            Check(opens == 0 && grants == 1 && !File.Exists(path));
            return;
        }
        if (test is "profile" or "bad-snapshot" or "lost-binding" or "mode-change")
        {
            await Reject<SitePauseRequired>(site.Resolve(Page, ct));
            Check(opens == 0 && grants == 0);
            Check(File.ReadAllText(log).Contains(test == "profile" ? "RecoveryProfileMismatch" : "RecoveryBindingInvalid"));
            return;
        }
        using var cancel = new CancellationTokenSource();
        var request = site.Resolve(Page, cancel.Token);
        await entered.Task.WaitAsync(ct);
        switch (test)
        {
            case "online":
                resume.SetResult();
                await request;
                Check(grants == 1 && opens == 1 && File.Exists(path));
                break;
            case "rejected-again":
                rejectAgain = true;
                resume.SetResult();
                await Reject<SitePauseRequired>(request);
                await Reject<SitePauseRequired>(site.Resolve(Page, ct));
                Check(grants == 1 && opens == 1 && !File.Exists(path));
                break;
            case "shared":
                var more = Enumerable.Range(0, 14).Select(_ => site.Resolve(Page, ct)).ToArray();
                cancel.Cancel();
                await Reject<OperationCanceledException>(request);
                resume.SetResult();
                await Task.WhenAll(more);
                Check(opens == 1 && grants == 14 && File.Exists(path) && !File.Exists(path + ".suspended"));
                Check(File.ReadAllText(log).Contains("RecoveryRequestSucceeded"));
                var ids = File.ReadLines(log).Select(line => JsonSerializer.Deserialize<JsonElement>(line))
                    .Where(x => x.GetProperty("reason").GetString() == "Extracted")
                    .Select(x => x.GetProperty("sequence").GetInt32());
                Check(ids.Distinct().Count() == 14);
                break;
            case "logout":
                account.Logout();
                await stopped.Task.WaitAsync(ct);
                await Reject<OperationCanceledException>(request);
                while (File.Exists(path + ".logout")) await Task.Delay(10, ct);
                Check(account.Account == null && Profile == null && !File.Exists(binding) && !File.Exists(path));
                break;
            case "manual":
                await account.Login(new Progress<LoginStep>(), ct);
                await Reject<OperationCanceledException>(request);
                Check(stopped.Task.IsCompleted && File.Exists(path) && grants == 0);
                break;
            case "cancel":
                cancel.Cancel();
                await stopped.Task.WaitAsync(ct);
                await Reject<OperationCanceledException>(request);
                Check(!File.Exists(path) && grants == 0);
                break;
            default:
                if (test == "changed") answer = Yes.Replace("123456789012", "123456789013");
                if (test == "ambiguous") answer = Yes + Yes.Replace("456789012345", "456789012346");
                if (test == "missing") answer = """{"LOGGED_IN":true}""";
                if (test == "challenge") answer = No + "g-recaptcha";
                if (test == "rate") rate = true;
                if (test == "cooldown") network = true;
                if (test == "busy") busy = true;
                if (test == "save") Directory.CreateDirectory(path + ".new");
                if (test == "repeat") answer = No;
                resume.SetResult();
                if (test == "rate") await Reject<ExtractionException>(request);
                else await Reject<SitePauseRequired>(request);
                using (var restarted = new YouTubeAccount(store))
                    await Reject<SitePauseRequired>(Site(restarted).Resolve(Page, ct));
                Check(grants == 0 && opens == 1 && !File.Exists(path));
                break;
        }
        var events = File.ReadAllText(log);
        Check(!events.Contains("private-") && !events.Contains("123456789012") && !events.Contains(Home)
            && !events.Contains("PLdemo") && !events.Contains("abc12345678") && !events.Contains("DATASYNC_ID"));
        if (test is "cooldown" or "rate" or "busy") Check(events.Contains("RecoveryCooldown"));
        if (test == "rate") Check(events.Contains("RateLimited"));
    }

    private async Task Scheduled(string test, LocalData data, Func<YouTubeAccount, YouTubeSite> site, CancellationToken ct)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        mode = YouTubeRecoveryMode.Scheduled;
        browserIdentity = "123456789012||456789012345";
        using var store = new YouTubeLogin(data, this, this, this, mode, clock);
        using var account = new YouTubeAccount(store);
        var path = data.Location("youtube.session");
        var log = data.Location("youtube-login.jsonl");
        async Task Until(string name, int count = 1)
        {
            while (true)
            {
                // 诊断采用尽力写入。轮询时不得占用写权限。
                using (var reader = new StreamReader(File.Open(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
                    if (reader.ReadToEnd().Split('\n').Count(l => l.Contains(name)) >= count) return;
                await Task.Delay(10, ct);
            }
        }
        if (test == "timer-unbound") answer = """{"LOGGED_IN":true}""";
        await account.Login(new Progress<LoginStep>(), ct);
        Check(account.Account == (test == "timer-unbound" ? "已验证 · 定时刷新未开启" : "已验证 · 定时刷新已开启"));
        var original = File.ReadAllBytes(path);
        if (test.StartsWith("download-") || test == "timer-restart")
        {
            downloadCase = test;
            bool restart = test is "timer-restart" or "download-expired" or "download-first-challenge"
                or "download-changed" or "download-cancel";
            if (restart) account.Dispose();
            clock.Advance(TimeSpan.FromMinutes(restart ? 900 : 100));
            using var restarted = restart ? new YouTubeAccount(store) : null;
            var auth = restarted ?? account;
            if (test == "download-expired") answer = No;
            Check(await auth.Validate(ct) == (test != "download-expired"));
            if (restart && test != "download-expired") Check(auth.Account == "已验证 · 首次下载时刷新");
            if (restart) clock.Advance(TimeSpan.FromHours(4));
            Check(opens == 0);
            var source = site(auth);
            var output = new Output(new(source.Id, "v1:video:abc12345678"), data.Location("demo.mp4"), new());
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task Download() => source.Download(output, data.Location("work"), true, new Progress<Transfer>(), cancel.Token);
            if (test == "download-expired")
            {
                await Reject<SitePauseRequired>(source.Resolve(Page, ct));
                Check(opens == 0 && !File.Exists(path));
                answer = Yes;
            }
            if (test == "download-rate")
            {
                await Reject<SitePauseRequired>(Download());
                Check(grants == 1 && opens == 0);
                return;
            }
            var run = Download();
            await entered.Task.WaitAsync(ct);
            Check(grants == (restart ? 0 : 1));
            if (test == "download-cancel")
            {
                cancel.Cancel();
                await Reject<OperationCanceledException>(run);
                await stopped.Task.WaitAsync(ct);
                await Until("RefreshCancelled");
                Check(grants == 0 && original.SequenceEqual(File.ReadAllBytes(path)));
                return;
            }
            if (test == "download-changed") browserIdentity = "123456789012||";
            if (test == "download-browser-challenge") answer = No + "g-recaptcha";
            resume.SetResult();
            if (test is "download-changed" or "download-repeat" or "download-first-challenge" or "download-browser-challenge")
            {
                await Reject<SitePauseRequired>(run);
                Check(grants == (test == "download-repeat" ? 2 : test == "download-changed" ? 0 : 1));
                if (test is "download-changed" or "download-browser-challenge")
                    Check(original.SequenceEqual(File.ReadAllBytes(path)));
                clock.Advance(TimeSpan.FromHours(4));
                await Task.Delay(100, ct);
                Check(opens == 1);
                return;
            }
            await Reject<InvalidDataException>(run);
            Check(grants == (restart ? 1 : 2) && opens == 1);
            Check(auth.Account == "已验证 · 定时刷新已开启");
            var trace = File.ReadAllText(log);
            Check(trace.Contains("Extracted") && trace.Contains(test switch {
                "download-expired" => "RecoveryRequestSucceeded",
                "timer-restart" => "FirstDownloadRefresh",
                _ => "ChallengeRefresh" }));
            await Reject<InvalidDataException>(Download());
            clock.Advance(TimeSpan.FromMinutes(109));
            Check(opens == 1);
            clock.Advance(TimeSpan.FromMinutes(1));
            await Until("RefreshSaved", test == "download-expired" ? 1 : 2);
            Check(opens == 2);
            return;
        }
        clock.Advance(TimeSpan.FromMinutes(100));
        Check(await account.Validate(ct));
        if (test == "timer-extract")
        {
            challenge = true;
            await Reject<ExtractionException>(site(account).Resolve(Page, ct));
            await Until("RefreshStopped");
        }
        if (test == "timer-dispose") account.Dispose();
        if (test == "timer-profile") Profile = Guid.NewGuid();
        clock.Advance(TimeSpan.FromMinutes(9));
        Check(opens == 0);
        clock.Advance(TimeSpan.FromMinutes(1));
        if (test is "timer-unbound" or "timer-dispose" or "timer-extract" or "timer-profile")
        {
            if (test == "timer-profile") await Until("RefreshStopped");
            clock.Advance(TimeSpan.FromDays(1));
            await Task.Delay(100, ct);
            Check(opens == 0);
            return;
        }
        await entered.Task.WaitAsync(ct);
        if (test == "timer-logout")
        {
            account.Logout();
            await stopped.Task.WaitAsync(ct);
            while (File.Exists(path + ".logout")) await Task.Delay(10, ct);
            Check(!File.Exists(path) && Profile == null);
            return;
        }
        if (test == "timer-manual")
        {
            await account.Login(new Progress<LoginStep>(), ct);
            Check(stopped.Task.IsCompleted && account.Account == "已验证 · 定时刷新已开启");
            await Until("RefreshCancelled");
            return;
        }
        if (test == "timer-changed") answer = Yes.Replace("123456789012", "123456789013");
        if (test == "timer-browser") browserIdentity = "123456789012||";
        if (test == "timer-challenge") answer = No + "g-recaptcha";
        if (test == "timer-save") Directory.CreateDirectory(path + ".new");
        if (test == "timer-repeat")
        {
            var request = site(account).Resolve(Page, ct);
            Check(!request.IsCompleted && grants == 0);
            resume.SetResult();
            await request;
            await Until("RefreshSaved");
            Check(grants == 1 && opens == 1 && !original.SequenceEqual(File.ReadAllBytes(path)));
            clock.Advance(TimeSpan.FromMinutes(110));
            await Until("RefreshSaved", 2);
            Check(opens == 2 && grants == 1);
            return;
        }
        resume.SetResult();
        await Until("RefreshStopped");
        Check(original.SequenceEqual(File.ReadAllBytes(path)));
        answer = Yes;
        Check(await account.Validate(ct));
        Check(account.Account == "已验证 · 定时刷新未开启");
        clock.Advance(TimeSpan.FromHours(4));
        await Task.Delay(100, ct);
        Check(opens == 1 && grants == 0);
    }

    private async Task PrepareOfflineProfile(LocalData data)
    {
        var root = data.Location("youtube-login");
        var dir = Directory.CreateDirectory(Path.Combine(root, Profile!.Value.ToString("N")));
        File.WriteAllText(dir.FullName + ".retained", "");
        using var driver = await Playwright.CreateAsync();
        await using var context = await driver.Chromium.LaunchPersistentContextAsync(dir.FullName,
            new() { Channel = "msedge", Headless = true, Offline = true, ChromiumSandbox = true,
                ServiceWorkers = ServiceWorkerPolicy.Block, Timeout = 20000 });
        await context.AddCookiesAsync([
            new() { Name = "SID", Value = "private-new", Url = Home, Expires = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds() },
            new() { Name = "OTHER", Value = "private-excluded", Url = Home, Expires = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds() }
        ]);
    }
}
