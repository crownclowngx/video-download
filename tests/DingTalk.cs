#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Providers.DingTalk;

static void Check(bool ok, string description)
{
    if (!ok) throw new Exception(description);
    Console.WriteLine("PASS " + description);
}
static async Task Reject<T>(Func<Task> action, string test) where T : Exception
{
    try { await action(); }
    catch (T e) when (!e.Message.Contains("private-signature")) { Check(true, test); return; }
    throw new Exception(test);
}

// 测试终端没有 UI 同步上下文。在队列发出保存完成通知后才允许下一轮操作。
static async Task Pump(DownloadQueue queue, CancellationToken ct)
{
    var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    void Saved() { if (queue.Idle) idle.TrySetResult(); }
    queue.Changed += Saved;
    try
    {
        if (queue.StorageError != null) throw new Exception("工作区保存失败");
        queue.Pump();
        await idle.Task.WaitAsync(ct);
    }
    finally { queue.Changed -= Saved; }
}

const string live = "https://n.dingtalk.com/dingding/live-room/index.html?roomId=ROOM&liveUuid=LIVE";
const string drive = "https://qr.dingtalk.com/page/yunpan?route=previewDentry&spaceId=SPACE&fileId=FILE&type=file";
const string meeting = "dingtalk:meeting/CONF";
const string minutes = "https://shanji.dingtalk.com/app/transcribes/NOTE";
var folder = Directory.CreateTempSubdirectory("shiliu-ding-");
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var ct = deadline.Token;
try
{
    var data = new LocalData(folder.FullName);
    var storage = new OutputStorage();
    var workspace = new Workspace(new WorkspaceFile(data), storage);
    var bin = workspace.Data.MediaToolDirectory = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
        ?? LocalData.Default().Location("tools/8.1.2");
    var tools = new MediaTools(data, workspace.Preferences);
    var budget = new Budget();
    var server = new Media();
    int concurrency = 2;
    using var transfer = new DingTalkTransfer(budget, server, () => concurrency);
    var pages = new Source();
    var site = new DingTalkSite(pages, transfer, tools, storage);
    var trap = new Trap();
    var sites = new Sites([site, trap], [], new(WebInputs.Candidates, trap.Id));
    var resolver = new InputResolver(sites);
    var links = new[] { live, drive, meeting, minutes };
    Check(links.All(url => site.Matches(url) && DingLink.Parse(url).Source == url), "四类入口规范来源可重开");
    const string conference = "https://meeting.dingtalk.com/record?conferenceId=CONF";
    var mixedInputs = resolver.Prepare($"直播 {live}，文件 {drive}\n会议 {conference}，闪记 {minutes}");
    Check(mixedInputs.Length == 4 && mixedInputs.All(i => i.Source.Site == site.Id)
        && mixedInputs.Select(i => DingLink.Parse(i.Source.Input).Source).SequenceEqual(links),
        "四类分享混合粘贴保持输入顺序和专属入口");
    var alternative = "https://h5.dingtalk.com/group-live-share/index.htm?type=2#/room/ROOM/live/LIVE";
    Check(DingLink.Parse(alternative).Source == live && DingLink.Parse(
        "https://alidocs.dingtalk.com/uni-preview?spaceId=SPACE&fileId=FILE").Source == drive,
        "片段路由与钉盘预览页归一");
    Check(resolver.Prepare("分享 " + live + "，另一个 " + drive + "\n" + live).Length == 2 && pages.Calls == 0,
        "分享提取、去重不联网");
    Check(!site.Matches(live.Replace("n.dingtalk.com", "n.dingtalk.com.example")) &&
        !site.Matches(live.Replace("https://", "http://")) && !site.Matches(live.Replace("n.", "test@n.")),
        "拒绝仿冒域名、明文链接和用户信息");
    foreach (var bad in new[] { live + "&roomId=other", drive + "&fileId=other", minutes + "/more", meeting + "/a/b" })
        Check(await resolver.Resolve(resolver.Prepare(bad).Single(), ct) is InputFailure && trap.Count == 0,
            "已认领的歧义输入不改道");
    using (var doc = JsonDocument.Parse("""{"corpId":"A","roomId":"ROOM","openLiveDetailModel":{"uuid":"LIVE","title":"A","playbackUrl":"https://vod.mcs.dingtalk.com/v.m3u8"}}"""))
    {
        Check(DingTalkResponses.Web(DingLink.Parse(live), doc.RootElement, "a")?.Items.Single().Right == SaveRight.Unknown
            && DingTalkResponses.Web(DingLink.Parse(live.Replace("LIVE", "OTHER")), doc.RootElement, "a") == null,
            "播放地址不能证明保存权限，拒绝其他场次");
    }
    foreach (var (url, json, expected) in new (string, string, SaveRight)[]
    {
        (live, """{"corpId":"A","roomId":"ROOM","liveDetails":[{"openLiveDetailModel":{"uuid":"LIVE","canDownload":true,"playbackUrl":"https://vod.mcs.dingtalk.com/x.m3u8"}}]}""", SaveRight.Granted),
        (drive, """{"corpId":"A","spaceId":"SPACE","fileId":"FILE","version":5,"canDownload":false}""", SaveRight.Denied),
        (meeting, """{"corpId":"A","conferenceId":"CONF","videoList":[{"recordId":"a","mediaId":"b","canDownload":true,"isEncrypted":true}]}""", SaveRight.Denied),
        (minutes, """{"corpId":"A","taskUuid":"NOTE","hasVideo":false}""", SaveRight.NoVideo),
        (minutes, """{"corpId":"A","taskUuid":"NOTE","canDownload":false,"video":{"mediaId":"V","canDownload":true}}""", SaveRight.Denied),
        (meeting, """{"corpId":"A","conferenceId":"CONF","canDownload":true,"videoList":[{"recordId":"a","mediaId":"b"}]}""", SaveRight.Unknown)
    })
    {
        using var sample = JsonDocument.Parse(json);
        Check(DingTalkResponses.Web(DingLink.Parse(url), sample.RootElement, "a")?.Items.Single().Right == expected,
            "官网候选响应按对象核权 " + DingLink.Parse(url).Kind);
    }
    foreach (var json in new[]
    {
        """{"conferenceId":"CONF","videoList":[]}""",
        """{"corpId":"A","conferenceId":"CONF","videoList":[{"corpId":"B","recordId":"a","mediaId":"b"}]}""",
        """{"corpId":"A","conferenceId":"CONF","hasMore":true,"videoList":[]}""",
        """{"corpId":"A","conferenceId":"CONF","videoList":[{"recordId":"a","mediaId":"b"},{"recordId":"a","mediaId":"c"}]}"""
    })
    {
        using var sample = JsonDocument.Parse(json);
        await Reject<InvalidDataException>(() => Task.FromResult(
            DingTalkResponses.Web(DingLink.Parse(meeting), sample.RootElement, "a")), "拒绝归属缺失、矛盾或不完整的会议目录");
    }

    var browser = new Browser(pages);
    var account = new DingTalkAccount(DingKind.Live, data, browser);
    var driveAccount = new DingTalkAccount(DingKind.Drive, data, browser);
    var authSource = new DingTalkSource([account, driveAccount]);
    var loginSite = new DingTalkSite(authSource, transfer, tools, storage);
    var loginResolver = new InputResolver(new Sites([loginSite], [account, driveAccount]));
    var request = loginResolver.Prepare(live).Single();
    Check(await loginResolver.Resolve(request, ct) is InputFailure { LoginSite: "dingtalk" }, "未登录按入口请求扫码");
    using (var stop = new CancellationTokenSource())
    {
        browser.Delay = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = account.Login(new Progress<LoginStep>(), stop.Token);
        stop.Cancel();
        browser.Delay.SetResult(Guid.NewGuid());
        await Reject<OperationCanceledException>(() => attempt, "扫码取消后迟到结果无效");
        Check(account.Account == null && !File.Exists(data.Location("dingtalk.session")), "取消登录不持久化");
        browser.Delay = null;
    }
    browser.Verified = false;
    await Reject<InvalidOperationException>(() => account.Login(new Progress<LoginStep>(), ct), "官网未复验不得登录");
    browser.Verified = true;
    browser.Delay = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int opened = browser.Opened;
    var pending = account.Login(new Progress<LoginStep>(), ct);
    var second = account.Login(new Progress<LoginStep>(), ct);
    browser.Delay.SetResult(Guid.NewGuid());
    await Task.WhenAll(pending, second);
    browser.Delay = null;
    Check(browser.Opened == opened + 1, "同一授权范围并发请求只开一个扫码窗口");
    Check(await account.Validate(ct) && await loginResolver.Resolve(request, ct) is ResolvedInput &&
        await loginResolver.Resolve(loginResolver.Prepare(drive).Single(), ct) is InputFailure { LoginSite: "dingtalk-drive" },
        "登录后原请求重试，钉盘不借用直播授权");
    if (OperatingSystem.IsWindows())
    {
        var restored = new DingTalkAccount(DingKind.Live, data, browser);
        var reopened = new DingTalkSource([restored]);
        browser.Offline = true;
        await Reject<HttpRequestException>(() => restored.Validate(ct), "离线重启保留待复验状态");
        browser.Offline = false;
        Check(restored.Account != null && await restored.Validate(ct), "网络恢复后可复验原绑定");
        Check((await reopened.Read(DingLink.Parse(live), null, ct)).Items.Length == 1, "重启从受保护的绑定恢复并重查官网");
    }
    browser.Expired = true;
    await Reject<LoginRequired>(() => loginSite.Resolve(live, ct), "会话明确失效转入待登录");
    Check(!File.Exists(data.Location("dingtalk.session")), "失效绑定已移除");
    browser.Expired = false;
    await account.Login(new Progress<LoginStep>(), ct);
    browser.Reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int cleared = browser.Forgotten;
    var reading = loginSite.Resolve(live, ct);
    account.Logout();
    Check(account.Account == null && browser.Forgotten == cleared, "退出立即撤销绑定，等待浏览器释放占用");
    browser.Reading.SetResult(await pages.Read(DingLink.Parse(live), null, ct));
    await Reject<LoginRequired>(() => reading, "退出后迟到的目录不发布");
    browser.Reading = null;
    Check(browser.Forgotten == cleared + 1 && !await account.Validate(ct), "退出后清理已释放的专用环境");

    var catalog = await site.Resolve(live + "&signature=private-signature", ct);
    var selection = new Selection(catalog);
    var node = catalog.Root.Children.Single();
    var file = node.File!;
    var options = selection.For(node);
    Check(catalog.Source == live && !file.Key.Contains("private-signature") &&
        options.Media == new MediaOptions(Container: "mp4"), "规范来源、文件键和 MP4 规格");
    Check(workspace.Library.Set(catalog, true) && workspace.Library.Contains(catalog.Key), "收藏按规范入口判重");
    foreach (var right in new[] { SaveRight.Denied, SaveRight.Unknown, SaveRight.Processing })
    {
        pages.Right = right;
        var blocked = await Preflight.Check(selection, folder.FullName, sites, workspace, ct);
        Check(blocked.Ready.Count == 0 && blocked.Problems.Count != 0 && server.Requests == 0, "预检阻断 " + right);
    }
    pages.Right = SaveRight.NoVideo;
    await Reject<InvalidDataException>(() => site.Resolve(minutes, ct), "无视频闪记不生成空文件");
    pages.Right = SaveRight.Granted;
    var disk = await site.Resolve(drive, ct);
    var diskNode = disk.Root.Children.Single();
    pages.Version = "V2";
    Check((await site.Inspect(diskNode.File!, options, ct)).Access == Access.Denied, "同编号换版不自动重定位");
    pages.Version = "V1";
    await Reject<InvalidDataException>(() => site.Resolve(drive + "&version=V0", ct),
        "指定钉盘版本缺失时不静默改用最新版本");
    pages.Scope = "B";
    Check((await site.Inspect(file, options, ct)).Access == Access.Denied, "组织变化拒绝旧引用");
    pages.Scope = "A";
    var single = await site.Resolve(meeting + "/second", ct);
    var chosen = new Selection(single);
    Check(chosen.Plan(folder.FullName) is [var planned] && planned.Node.Number == "02"
        && planned.Output.File.Key.Contains("second"), "会议跨页定位指定第二段");
    chosen.Select(single.Root.Id);
    await chosen.ResolveSelected(ct);
    Check(chosen.Plan(folder.FullName).Count == 2, "整场范围补齐全部页");
    var all = new Selection(await site.Resolve(meeting, ct));
    pages.BadPage = true;
    await Reject<InvalidDataException>(() => all.ResolveSelected(ct), "续页失败不伪造空页");
    pages.BadPage = false;
    await all.ResolveSelected(ct);
    pages.DenyFirst = true;
    var mixed = await Preflight.Check(all, folder.FullName, sites, workspace, ct);
    Check(mixed.Ready.Count == 1 && mixed.Ready.Single().Node.Number == "02" &&
        mixed.Problems.Count == 1, "单段无权不阻塞其他录像");
    pages.DenyFirst = false;
    pages.HideSecond = true;
    var old = new Selection(single);
    await old.RefreshIdentity("dingtalk-meeting", ct);
    Check(old.Plan(folder.FullName).Count == 0 && (await Preflight.Check(old, folder.FullName, sites, workspace, ct)).Problems.Count > 0,
        "换号后原段消失不误选相邻录像");
    pages.HideSecond = false;
    foreach (var bad in new[] { "key", "live", "foreign", "raw", "redirect", "cut", "fullChild", "fullRedirect" })
    {
        server.Fault = bad;
        var report = await sites.Inspect(file, options, ct);
        Check(report.Access is Access.Denied or Access.Unknown, "拒绝异常清单 " + bad);
    }
    server.Fault = "limited";
    var count = server.Requests;
    await Reject<InvalidOperationException>(() => site.Inspect(file, options, ct), "收到限流时停止");
    Check(server.Requests == count + 1 && budget.Active == 0, "限流不循环重试且释放配额");
    server.Fault = "";
    pages.Raw = true;
    Check((await site.Inspect(file, options, ct)).Access == Access.Denied, "禁止整片和原件回退");
    pages.Raw = false;
    var batch = await Preflight.Check(selection, folder.FullName, sites, workspace, ct);
    Check(batch.Ready.Count == 1 && batch.Ready[0].Output.OptionScope != null && budget.Metadata > 0,
        "预检真实解析清单并冻结规格");
    if (!MediaTools.HasPair(bin)) throw new Exception("需先准备本地 FFmpeg 与 FFprobe，再执行离线验收。");
    await server.Prepare(bin, folder.FullName, ct);
    var work = Directory.CreateDirectory(data.Location("work")).FullName;
    var output = batch.Ready.Single().Output with { Path = Path.Combine(work, "out.mp4") };
    Task Download(bool restart = false) => site.Download(output, work, restart, new Progress<Transfer>(), ct);
    pages.Right = SaveRight.Denied;
    await Reject<InvalidDataException>(() => Download(), "预检后撤权执行时停止");
    pages.Right = SaveRight.Granted;
    server.Fault = "hold";
    concurrency = 1;
    using (var pause = CancellationTokenSource.CreateLinkedTokenSource(ct))
    {
        var partial = site.Download(output, work, false, new Progress<Transfer>(), pause.Token);
        await server.Blocked.Task.WaitAsync(ct);
        pause.Cancel();
        await Reject<OperationCanceledException>(() => partial, "分片中断立即释放请求并保留第一段");
        Check(budget.Active == 0 && !File.Exists(output.Path)
            && Directory.GetFiles(Path.Combine(work, "ding"), "*.ts.json").Length == 1, "暂停没有半成品");
    }
    server.Fault = "";
    var beforeRestart = budget.Downloads;
    using (var resumed = new DingTalkTransfer(budget, new Forward(server), () => 1))
    {
        var recovered = new DingTalkSite(pages, resumed, new MediaTools(data, workspace.Preferences), storage);
        await recovered.Download(output, work, false, new Progress<Transfer>(), ct);
    }
    Check(budget.Downloads == beforeRestart + 1 && File.Exists(output.Path), "新处理实例验证旧分片后仅下载缺失的第二段");
    workspace.Data.MediaToolDirectory = data.Location("missing-tools");
    await Reject<InvalidOperationException>(() => Download(), "指定媒体工具丢失时停止，无隐式安装");
    workspace.Data.MediaToolDirectory = bin;
    var beforeRollback = budget.Downloads;
    await Download();
    Check(budget.Downloads == beforeRollback && File.Exists(output.Path), "恢复原工具目录后复用通过复核的输入");
    server.Fault = "expire";
    var before = pages.Calls;
    await Download(true);
    Check(pages.Calls == before + 2 && server.Expired && File.Exists(output.Path) &&
        budget.Downloads >= 3 && budget.Active == 0 && !server.Leaked, "过期重取一次，真实分片与 MP4 音视频校验通过");
    var prior = server.SegmentsRead;
    await Download();
    Check(server.SegmentsRead == prior + 2, "断点重启用强版本证据复查已下载分片");
    pages.Identity = "changed";
    await Reject<RestartRequired>(() => Download(), "更换账号不复用原断点");
    pages.Identity = "one";
    server.Tag = "new";
    await Reject<RestartRequired>(() => Download(), "远端 ETag 变化必须确认重下");
    concurrency = 2;
    await Download(true);
    Check(server.Max >= 2 && budget.Active == 0, "确认重下后并发补齐并释放配额");
    File.AppendAllText(Directory.GetFiles(Path.Combine(work, "ding"), "*.ts").First(), "corrupt");
    await Reject<RestartRequired>(() => Download(), "本地摘要不匹配必须确认");
    server.Tag = null;
    await Download(true);
    await Reject<RestartRequired>(() => Download(), "没有强版本证据不能复用");
    server.Tag = "fresh";
    server.Fault = "split";
    var split = await site.Inspect(file, options, ct);
    Check(split.Access == Access.Allowed && split.Bytes > 0 && split.TemporaryBytes == split.Bytes,
        "分轨主清单按组合码率估算成品和临时空间");
    await Download(true);
    Check(File.Exists(output.Path) && Directory.GetFiles(Path.Combine(work, "ding"), "*-local.m3u8").Length == 2,
        "分轨 fMP4 经本地清单映射到同一成品并验证音视频");
    server.Fault = "";
    var official = new SampleBrowser();
    var accounts = Enum.GetValues<DingKind>().Select(kind => new DingTalkAccount(kind, data, official)).ToArray();
    foreach (var a in accounts) await a.Login(new Progress<LoginStep>(), ct);
    var wired = new DingTalkSite(new DingTalkSource(accounts), transfer, tools, storage);
    var productionFlow = new Sites([wired], accounts);
    {
        var partialData = new LocalData(Directory.CreateDirectory(data.Location("single")).FullName);
        var destination = Directory.CreateDirectory(data.Location("selected")).FullName;
        var isolated = new Workspace(new WorkspaceFile(partialData), storage);
        var one = new Selection(await wired.Resolve(conference + "&recordId=second", ct));
        await one.ResolveSelected(ct);
        var plan = await Preflight.Check(one, destination, productionFlow, isolated, ct);
        var queue = new DownloadQueue(productionFlow, isolated, new TemporaryCleanup(isolated, new TemporaryDirectory()));
        Check(queue.CommitSelection(one, plan, destination) == QueueResult.Applied, "只提交指定会议录制段");
        await Pump(queue, ct);
        var entry = queue.Jobs.Single().Files.Single();
        Check(entry.Output.File.Key.Contains(":second:") && entry.State == Status.Completed &&
            Directory.EnumerateFiles(destination, "*.mp4", SearchOption.AllDirectories).Single() == entry.Output.Path,
            "指定第二段只发布第二段成品");
    }
    foreach (var url in links)
    {
        var current = new Selection(await wired.Resolve(url, ct));
        await current.ResolveSelected(ct);
        var plan = await Preflight.Check(current, folder.FullName, productionFlow, workspace, ct);
        var queue = new DownloadQueue(productionFlow, workspace, new TemporaryCleanup(workspace, new TemporaryDirectory()));
        Check(plan.Problems.Count == 0 && plan.Ready.Count == (url == meeting ? 2 : 1)
            && queue.CommitSelection(current, plan, folder.FullName) == QueueResult.Applied,
            "提交 " + DingLink.Parse(url).Kind + string.Join("，", plan.Problems));
        var job = queue.Jobs.Single(j => j.Source == url);
        if (url == live)
        {
            official.Expired = true;
            await Pump(queue, ct);
            Check(job.State == Status.Login, "执行时失去站点授权只阻塞所属文件");
            queue.Authenticated("dingtalk-drive");
            Check(job.State == Status.Login, "重新登录钉盘不重启直播");
            official.Expired = false;
            await accounts.Single(a => a.Kind == DingKind.Live).Login(new Progress<LoginStep>(), ct);
            queue.Authenticated("dingtalk");
        }
        while (job.Files.Any(e => e.State == Status.Waiting))
            await Pump(queue, ct);
        Check(job.Files.All(e => e.State == Status.Completed && File.Exists(e.Output.Path)), "队列校验和发布 " + url.Split('?')[0]);
    }
    foreach (var a in accounts) a.Logout();
    var restoredWorkspace = new Workspace(new WorkspaceFile(data), storage);
    Check(restoredWorkspace.Jobs.Count == 4 && restoredWorkspace.Jobs.SelectMany(j => j.Files).Count() == 5
        && restoredWorkspace.Library.Contains(catalog.Key), "当前快照四个来源、五个成品和收藏重启恢复");
    var text = Directory.GetFiles(folder.FullName, "*", SearchOption.AllDirectories)
        .Where(f => Path.GetExtension(f) is ".m3u8" or ".json").Select(File.ReadAllText);
    Check(!text.Any(s => s.Contains("private-signature") || s.Contains("vod.mcs.dingtalk.com")),
        "断点、本地清单、工作区均无签名与远端播放地址");
    Check(!server.Leaked && budget.Active == 0 && budget.Bytes > 0, "媒体请求无凭据，分用途预算配额全部归还");
}
finally { folder.Delete(true); }

sealed class Budget : ITransferBudget
{
    public int Active, Metadata, Downloads;
    public long Bytes;
    public int MiB => 0;
    public Task<IDisposable> Acquire(string host, CancellationToken token, TransferPurpose purpose = TransferPurpose.Download)
    {
        if (host != "vod.mcs.dingtalk.com") throw new Exception("越界");
        Interlocked.Increment(ref Active);
        if (purpose == TransferPurpose.Metadata) Interlocked.Increment(ref Metadata);
        else Interlocked.Increment(ref Downloads);
        return Task.FromResult<IDisposable>(new Slot(this));
    }
    public Task Wait(int bytes, CancellationToken token) { Interlocked.Add(ref Bytes, bytes); return Task.CompletedTask; }
    sealed class Slot(Budget owner) : IDisposable { public void Dispose() => Interlocked.Decrement(ref owner.Active); }
}
sealed class Browser(Source source) : IDingBrowser
{
    public bool Verified = true, Expired, Offline;
    public int Opened, Forgotten;
    public TaskCompletionSource<Guid>? Delay;
    public TaskCompletionSource<DingPage>? Reading;
    public Task<Guid> Open(DingLink? target, CancellationToken ct)
    {
        Opened++;
        return Delay?.Task ?? Task.FromResult(Guid.NewGuid());
    }
    public Task<bool> Verify(Guid profile, DingLink? target, CancellationToken ct) =>
        Offline ? throw new HttpRequestException() : Task.FromResult(Verified);
    public Task<DingPage> Read(Guid profile, DingLink link, CancellationToken ct) =>
        Expired ? throw new LoginRequired("过期") : Reading?.Task ?? source.Read(link, null, ct);
    public void Forget(Guid profile) => Forgotten++;
}
sealed class Source : IDingSource
{
    public string Scope = "A", Version = "V1", Identity = "one";
    public bool Raw, BadPage, DenyFirst, HideSecond;
    public int Calls;
    public SaveRight Right = SaveRight.Granted;
    public bool Current(string id) => id == Identity;
    public Task<DingPage> Read(DingLink link, string? cursor, CancellationToken ct)
    {
        Calls++;
        if (cursor != null && BadPage) throw new InvalidDataException("离线续页失败");
        var name = link.Kind.ToString();
        bool pages = link.Kind == DingKind.Meeting;
        var item = pages ? cursor == null ? "first" : "second" : link.Id;
        var url = new Uri("https://vod.mcs.dingtalk.com/" + (Raw ? "full.mp4" : "media.m3u8") + "?private-signature=" + Calls);
        var video = new DingVideo(item, item, Version, name + " " + item,
            DenyFirst && item == "first" ? SaveRight.Denied : Right, url, 4);
        return Task.FromResult(new DingPage(name, Scope, Identity, HideSecond && item == "second" ? [] : [video],
            pages && cursor == null ? "p2" : null));
    }
}

// 虚构网页响应，走生产的解析、账号、预检和发布路径。不能用于证明真实网页字段。
sealed class SampleBrowser : IDingBrowser
{
    public bool Expired;
    public Task<Guid> Open(DingLink? target, CancellationToken ct) => Task.FromResult(Guid.NewGuid());
    public Task<bool> Verify(Guid profile, DingLink? target, CancellationToken ct) => Task.FromResult(!Expired);
    public void Forget(Guid profile) { }
    public Task<DingPage> Read(Guid profile, DingLink link, CancellationToken ct)
    {
        if (Expired) throw new LoginRequired("需重新扫码");
        const string playUrl = "https://vod.mcs.dingtalk.com/media.m3u8?private-signature=trial";
        object data = link.Kind switch
        {
            DingKind.Live => new { roomId = "ROOM", openLiveDetailModel = new { uuid = "LIVE", title = "Live", canDownload = true, playbackUrl = playUrl } },
            DingKind.Drive => new { spaceId = "SPACE", fileId = "FILE", version = 1, fileName = "Drive", canDownload = true, playUrl, duration = 4000 },
            DingKind.Meeting => new
            {
                conferenceId = "CONF",
                title = "Meeting",
                videoList = new[] { "first", "second" }
                .Select(id => new { recordId = id, mediaId = "media_" + id, title = id, canDownload = true, playUrl, duration = 4000 })
            },
            _ => new { taskUuid = "NOTE", title = "Minutes", hasVideo = true, video = new { mediaId = "VIDEO", canDownload = true, playUrl, duration = 4000 } }
        };
        var root = JsonSerializer.SerializeToElement(new { corpId = "A", success = true, data });
        return Task.FromResult(DingTalkResponses.Web(link, root, profile.ToString("N")) ?? throw new Exception("响应未映射"));
    }
}

sealed class Trap : ISite
{
    public string Id => "generic";
    public string Name => "trap";
    public int Count;
    public bool Matches(string input) => true;
    public Task<Catalog> Resolve(string input, CancellationToken token) { Count++; throw new Exception(); }
    public Task<Availability> Inspect(Resource file, Options options, CancellationToken token) => throw new Exception();
    public Task Download(Output output, string work, bool allowRestart, IProgress<Transfer> progress, CancellationToken token) => throw new Exception();
}

sealed class Forward(Media server) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        server.Replay(request, ct);
}
sealed class Media : HttpMessageHandler
{
    public string Fault = "";
    public string? Tag = "first";
    public int Requests, Max, SegmentsRead;
    int running;
    public bool Expired, Leaked;
    public TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<HttpResponseMessage> Replay(HttpRequestMessage request, CancellationToken ct) => SendAsync(request, ct);
    byte[][] parts = [];
    readonly Dictionary<string, byte[]> tracks = [];
    public async Task Prepare(string bin, string directory, CancellationToken ct)
    {
        var info = new ProcessStartInfo(Path.Combine(bin, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = directory,
            ArgumentList = { "-hide_banner","-loglevel","error","-nostdin","-f","lavfi","-i",
                "testsrc2=s=192x108:r=25","-f","lavfi","-i","anullsrc=r=44100:cl=stereo","-t","4",
                "-c:v","libx264","-preset","ultrafast","-g","50","-c:a","aac","-f","hls",
                "-hls_time","2","-hls_segment_filename","seg%d.ts","sample.m3u8" }
        };
        using var task = Process.Start(info)!;
        await task.WaitForExitAsync(ct);
        if (task.ExitCode != 0) throw new Exception("测试片段生成失败");
        parts = [File.ReadAllBytes(Path.Combine(directory, "seg0.ts")), File.ReadAllBytes(Path.Combine(directory, "seg1.ts"))];
        foreach (var name in new[] { "v", "a" })
        {
            var split = Directory.CreateDirectory(Path.Combine(directory, name)).FullName;
            var settings = new ProcessStartInfo(info.FileName)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                WorkingDirectory = split,
                ArgumentList = { "-hide_banner","-loglevel","error","-nostdin","-i",Path.Combine(directory,"sample.m3u8"),
                    "-map","0:"+name+":0","-c","copy","-bsf:a","aac_adtstoasc","-f","hls",
                    "-hls_segment_type","fmp4","-hls_time","2","list.m3u8" }
            };
            using var child = Process.Start(settings)!;
            var diagnostic = await child.StandardError.ReadToEndAsync(ct);
            await child.WaitForExitAsync(ct);
            if (child.ExitCode != 0) throw new Exception($"分轨样本 {name} 生成失败 {diagnostic}");
            foreach (var f in Directory.GetFiles(split))
                tracks.Add("/" + name + "/" + Path.GetFileName(f), File.ReadAllBytes(f));
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Interlocked.Increment(ref Requests);
        if (request.Headers.Any(h => h.Key is not "Range")) Leaked = true;
        var path = request.RequestUri!.AbsolutePath;
        if (Fault == "split" && tracks.TryGetValue(path, out var content))
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        if (path == "/media.m3u8")
        {
            if (Fault == "limited") return new(HttpStatusCode.TooManyRequests);
            if (Fault == "redirect") return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://elsewhere.test/secret") } };
            if (Fault == "fullRedirect") return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://vod.mcs.dingtalk.com/full.mp4") } };
            if (Fault is "split" or "fullChild")
            {
                string master = "#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"audio\",DEFAULT=YES,URI=\"a/list.m3u8\"\n"
                    + "#EXT-X-STREAM-INF:BANDWIDTH=500000,RESOLUTION=192x108,CODECS=\"avc1.42c00b,mp4a.40.2\",AUDIO=\"audio\"\n"
                    + (Fault == "split" ? "v/list.m3u8" : "full.mp4");
                return new(HttpStatusCode.OK) { Content = new StringContent(master) };
            }
            var list = "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:2,\ns0.ts?private-signature=x\n#EXTINF:2,\ns1.ts?private-signature=x\n#EXT-X-ENDLIST\n";
            list = Fault switch
            {
                "key" => list.Replace("#EXTM3U", "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128"),
                "live" => list.Replace("#EXT-X-ENDLIST", ""),
                "foreign" => list.Replace("s0.ts", "https://bad.example/x.ts"),
                "raw" => "stub",
                "cut" => list.Replace("#EXTINF:2,", "#EXTINF:1,"),
                _ => list
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(list) };
        }
        if (path is not ("/s0.ts" or "/s1.ts")) throw new Exception("请求了意外的地址");
        if (Fault == "hold" && path == "/s1.ts")
        {
            Blocked.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }
        if (Fault == "expire" && path == "/s1.ts" && !Expired)
        {
            Expired = true; return new(HttpStatusCode.Forbidden);
        }
        Interlocked.Increment(ref SegmentsRead);
        var active = Interlocked.Increment(ref running);
        lock (this) Max = Math.Max(Max, active);
        try { await Task.Delay(45, token); }
        finally { Interlocked.Decrement(ref running); }
        var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(parts[path == "/s0.ts" ? 0 : 1]) };
        if (Tag != null) result.Headers.ETag = new EntityTagHeaderValue("\"" + Tag + "\"");
        return result;
    }
}
