#:project ../src/VideoDownload/VideoDownload.csproj
#:package Avalonia.Headless@12.1.6
#:property PublishAot=false
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VideoDownload;
using VideoDownload.Core;
using VideoDownload.Infrastructure;
using VideoDownload.Manifests;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Providers.YouTube;

var live = args.Contains("--public");
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
var ct = timeout.Token;
var folder = Directory.CreateTempSubdirectory("shiliu-yt-test-");
try
{
    var root = folder.FullName;
    var local = new LocalData(root);
    var workspace = new Workspace(new WorkspaceFile(local), new OutputStorage());
    workspace.Data.Directory = root;
    var tools = workspace.Data.MediaToolDirectory = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
        ?? LocalData.Default().Location("tools/8.1.2");
    if (!MediaTools.HasPair(tools)) throw new Exception("需要 FFmpeg 和 FFprobe");
    var media = new MediaTools(local, workspace.Preferences);
    var bandwidth = new Bandwidth();
    var temp = new TemporaryCleanup(workspace, new TemporaryDirectory());
    using var channel = new ProcessChannel(ExtractionTools.Default(LocalData.Default()).Prepare, TimeSpan.FromSeconds(60));
    using var fixture = new Fixture();
    if (!live) await fixture.Generate(tools, root, ct);
    var budget = new Meter(bandwidth);
    int ranges = 2;
    using var transfer = live ? YouTubeTransfer.Create(budget) : new YouTubeTransfer(budget, fixture, () => ranges);
    var site = new YouTubeSite(live ? new MediaExtractor(channel) : fixture, transfer, media, workspace.Storage);
    var sites = new Sites([site], [], new(WebInputs.Candidates, null, site.Id));
    var resolver = new InputResolver(sites);
    var queue = new DownloadQueue(sites, workspace, temp);
    var id = live ? "DTi8wZ1a1TA" : "A_1-3456789";
    var url = $"https://youtu.be/{id}?si=private-value";
    var source = $"https://www.youtube.com/watch?v={id}";
    Check(site.Matches(url) && site.Matches(source) && site.Matches("https://youtube.com/shorts/" + id)
        && resolver.Prepare("分享：" + url + "。").Single().Source.Site == site.Id, "专属分享、短链与 Shorts");
    Check(!new[] { "https://youtube.com/playlist?list=PL1", source + "&v=" + id, url.Replace(".be", ".be.invalid"),
        url.Replace(".be", ".be:123"), url.Replace("https:", "ftp:"), url.Replace(id, id + "a"),
        url.Replace("youtu", "user@youtu") }.Any(site.Matches), "拒绝伪造或歧义入口");
    if (!live)
    {
        await Lists();
        await Courses();
        await Failures();
    }
    Desktop();

    async Task Courses()
    {
        var catalogSite = new YouTubeSite(fixture, transfer, media, workspace.Storage, playlists: true);
        var registry = new Sites([catalogSite], [], new(WebInputs.Candidates, null, catalogSite.Id));
        var inputs = new InputResolver(registry);
        var shelf = new ManifestLibrary(new ManifestFiles(local));
        var downloads = new ManifestDownloads(shelf, registry, inputs, [new YouTubeOverview()]);
        registry.All.Add(downloads.Id, downloads);
        var before = fixture.Items;
        var path = local.Location("course.json");
        File.WriteAllText(path, """
            {"schemaVersion":1,"id":"yt","title":"暑期课程","revision":"v1","items":[
              {"id":"year","type":"group","title":"2026 年","children":[
                {"id":"course","type":"group","title":"流体力学","url":"https://www.youtube.com/playlist?list=PLdemo",
                 "description":"课程简介","children":[
                  {"id":"first","type":"source","title":"第一讲","url":"https://youtu.be/test0000001"},
                  {"id":"second","type":"source","title":"第二讲","description":"00:18:00 讲师","url":"https://www.youtube.com/watch?v=test0000002"}
                ]}]}]}
            """);
        var entry = shelf.Open(path);
        async Task<Selection> Open(ShelfEntry origin, ManifestNode item)
        {
            var input = ManifestDownloads.Request(origin, item, false);
            return new(((ResolvedInput)await inputs.Resolve(input, ct)).Catalog);
        }
        var course = entry.Document.Items[0].Children![0];
        var all = await Open(entry, course);
        var plan = await Preflight.Check(all, root, registry, workspace, ct);
        Check(!all.HasPendingResolution() && plan is { Ready.Count: 3, UnknownSizes: 2 } &&
            catalogSite.DescribeFile(source + "&list=PLdemo") == null && fixture.Items == before,
            "离线列出两讲和综合资料，带播放列表的入口不折成单条");
        var single = await Open(entry, course.Children![0]);
        var files = single.Plan(root);
        var summary = files.Single(p => p.Output.Path.EndsWith("综合.md"));
        var preview = await downloads.Preview(summary.Node.File!, summary.Output.Options, ct);
        Check(files.Count == 2 && summary.Output == plan.Ready.First().Output &&
            preview?.Text is { } md && md.Contains("课程简介") && md.Contains("第二讲") && md.Contains("00:18:00 讲师")
            && md.Contains("watch?v=test0000002") && md.Contains("2026 年"), "单讲附带整门课的目录、原址与说明");
        single.Select(summary.Node.Id);
        var report = await Preflight.Check(single, root, registry, workspace, ct);
        var courseQueue = new DownloadQueue(registry, workspace, temp);
        Check(report.Ready.Count == 1 && courseQueue.CommitSelection(single, report, root) == QueueResult.Applied,
            "单独提交综合.md");
        await RunOne(courseQueue, courseQueue.Jobs.Last().Files.Single());
        Check(File.ReadAllText(summary.Output.Path) == preview!.Text && fixture.Items == before &&
            (await Preflight.Check(all, root, registry, workspace, ct)).Downloaded == 1,
            "综合资料预览与发布一致，同课程版本跳过已发布说明");
        workspace.Data.Jobs.Clear();
        if (args is ["--manifest", var inputPath, ..])
        {
            var original = shelf.Open(Path.GetFullPath(inputPath));
            var title = original.Document.Items.First();
            var topic = title.Children!.First(g => g.Title.StartsWith("湍流燃烧"));
            int videos = 0, summaries = 0;
            foreach (var group in original.Document.Items.Prepend(topic))
            {
                var watch = Stopwatch.StartNew();
                var picked = await Open(original, group);
                var result = await Preflight.Check(picked, root, registry, workspace, ct);
                var count = result.Ready.Count(p => p.Output.File.Site == catalogSite.Id);
                var notes = result.Ready.Count - count;
                Check(!picked.HasPendingResolution() && fixture.Items == before && result.Problems.Count == 0,
                    $"离线核对 {count} 个视频、{notes} 份说明，耗时 {watch.ElapsedMilliseconds} ms");
                if (group == topic)
                {
                    if (count != 15 || notes != 1) throw new Exception("专题范围不符");
                    if (args.Length == 3)
                    {
                        var note = result.Ready.Single(p => p.Output.File.Site == downloads.Id);
                        using var dest = new StreamWriter(new FileStream(args[2], FileMode.CreateNew));
                        dest.Write((await downloads.Preview(note.Node.File!, note.Output.Options, ct))!.Text);
                    }
                    continue;
                }
                if (group == title && count != 58) throw new Exception("年度范围不符");
                videos += count;
                summaries += notes;
            }
            Check(videos == 813 && summaries > 0, $"完整清单 {videos} 条、{summaries} 份课程说明，未联网");
        }
    }

    async Task Lists()
    {
        using var account = new YouTubeAccount(_ => Task.FromResult<IYouTubeSession>(new Session(fixture)));
        var enabled = new YouTubeSite(fixture, transfer, media, workspace.Storage, account, playlists: true);
        var registry = new Sites([enabled], [account]);
        const string list = "https://www.youtube.com/playlist?list=PLexample";
        Check(enabled.Matches(list) && !enabled.Matches(list.Replace("PLexample","RDexample"))
            && !enabled.Matches(list.Replace("PLexample","WL")) && !enabled.Matches(list + "&list=PLother"),
            "明确识别稳定列表，排除动态推荐、私有短代号和歧义列表");
        await Reject<InvalidDataException>(() => enabled.Resolve(source + "&list=PLexample&index=10001",ct));
        var catalog = await enabled.Resolve(list, ct);
        var selection = new Selection(catalog);
        var rootNode = catalog.Root;
        var nodes = rootNode.Children;
        Check(nodes.Count == 99 && fixture.Items == 0 && rootNode.HasMore && !site.Matches(list),
            "纯列表只取首页摘要，未启用时不接管列表");
        selection.Select(nodes[0].Id, nodes[1].Id, nodes[4].Id);
        selection.Override(nodes[4], new(Media: new(Container: "mp4", QualityLimit: 360)));
        await selection.ResolveSelected(ct);
        var planned = selection.Plan(root);
        var check = await Preflight.Check(selection, root, registry, workspace, ct);
        Check(check.Ready.Count == 3 && fixture.Items == 0 && check.UnknownSizes == 3 && planned.SequenceEqual(check.Ready)
            && check.Ready.Select(x => x.Output.Options.Media!.QualityLimit).SequenceEqual([0,0,360])
            && catalog.Title == "示例课程" && rootNode.Title == catalog.Title
            && check.Ready.Last().Output.Path.EndsWith(Path.Combine("示例课程","005 第五项.mp4")),
            "100 项选 1、2、5，入队前零次取流，单项覆盖和目录一致");
        selection.Folders.Clear();
        selection.Numbered = false;
        var flat = await Preflight.Check(selection, root, registry, workspace, ct);
        Check(flat.Ready.SequenceEqual(selection.Plan(root)) &&
            flat.Ready.Last().Output.Path == Path.Combine(root,"第五项.mp4"), "关闭目录和原序号后预览与预检一致");
        selection.Folders.Add("playlist");
        selection.Numbered = true;
        fixture.Fault = "one-denied";
        var partial = await Preflight.Check(selection,root,registry,workspace,ct);
        Check(partial.Problems.Count == 0 && partial.Ready.SequenceEqual(planned) && fixture.Items == 0
            && (await registry.Inspect(nodes[1].File!, selection.For(nodes[1]), ct)).Access == Access.Required,
            "自动提交延后取址，用户主动检查时仍可识别需要登录的单项");
        fixture.Fault = "second";
        await Reject<LoginRequired>(() => selection.Expand(rootNode, ct));
        fixture.Fault = "drift";
        await Reject<InvalidDataException>(() => selection.Expand(rootNode, ct));
        fixture.Fault = "";
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Reject<OperationCanceledException>(() => selection.Expand(rootNode, stop.Token));
        Check(nodes.Count == 99, "续页授权、错序和取消不污染已发布页");
        await selection.Expand(rootNode, ct);
        Check(nodes.Count == 100 && nodes[0].Id != nodes[99].Id && nodes[0].File!.Reference == nodes[99].File!.Reference,
            "重复资源位置独立");
        fixture.Fault = "missing-title";
        var whole = new Selection(await enabled.Resolve(list, ct));
        Check(!whole.HasPendingResolution() && whole.Catalog.Root.Children.All(n => n.File!.DeferSample),
            "69 条列表首页已就绪，不等待视频样本");
        await whole.ResolveSelected(ct);
        var all = whole.Plan(root);
        Check(all.Count == 69 && !whole.Catalog.Root.HasMore
            && all.Select(x => x.Node.Number).SequenceEqual(Enumerable.Range(1, 69).Select(n => n.ToString("D3")))
            && all[^1].Output.Path.EndsWith(Path.Combine("示例课程","069 第69项.mp4")),
            "整表单页完成，隐藏第 70 项并用原列表名建目录");
        var beforeCheck = fixture.Items;
        var fullCheck = await Preflight.Check(whole, root, registry, workspace, ct);
        Check(fullCheck.Problems.Count == 0 && fullCheck.Ready.SequenceEqual(all) && fixture.Items == beforeCheck
            && fullCheck.UnknownSizes == 69, "整表本地预检 69 项，不取播放地址");
        fixture.Fault = "hidden-boundary";
        var afterHidden = await enabled.Resolve(source.Replace(id, Fixture.Id(1)) + "&list=PLexample&index=100", ct);
        Check(new Selection(afterHidden).Plan(root).Single().Node.Number == "100"
            && afterHidden.Root.Children.Count == 99 && afterHidden.Title == "PLexample",
            "隐藏第 99 项仍按上游位置定位，列表名缺失时使用列表 ID");
        await Reject<InvalidDataException>(() => enabled.Resolve(source.Replace(id, Fixture.Id(99)) + "&list=PLexample&index=99", ct));
        fixture.Fault = "";
        var late = await enabled.Resolve(source.Replace(id, Fixture.Id(1)) + "&list=PLexample&index=100", ct);
        Check(new Selection(late).Plan(root).Single().Node.Number == "100", "当前项不在首屏时预定位");
        await Reject<InvalidDataException>(() => enabled.Resolve(source + "&list=PLexample", ct));
        fixture.Fault = "restricted";
        var resource = nodes[1].File!;
        Check((await registry.Inspect(resource, resource.Profile!.Defaults, ct)).Access == Access.Required,
            "访客需登录");
        var bound = new InputResolver(registry);
        var original = bound.Prepare(source, enabled.Id, [check.Ready.Last().Output]).Single();
        Check(await bound.Resolve(original,ct) is InputFailure { LoginSite: YouTubeSite.SiteId },
            "解析授权错误定位到本站");
        var pending = new TaskCompletionSource<IYouTubeSession>();
        using (var interrupted = new YouTubeAccount(_ => pending.Task))
        using (var cancelLogin = new CancellationTokenSource())
        {
            var waiting = interrupted.Login(new Progress<LoginStep>(),cancelLogin.Token);
            cancelLogin.Cancel();
            var lateSession = new Session(fixture);
            pending.SetResult(lateSession);
            await Reject<OperationCanceledException>(() => waiting);
            Check(interrupted.Account == null && lateSession.Disposed && selection.Plan(root).SequenceEqual(planned),
                "取消丢弃迟到会话并保留勾选、目录和单项覆盖");
        }
        await account.Login(new Progress<LoginStep>(), ct);
        Check(await bound.Resolve(original,ct) is ResolvedInput reopened && reopened.Request == original
            && reopened.Request.History!.Single() == check.Ready.Last().Output, "登录返回沿用原请求和输出意图");
        Check((await registry.Inspect(resource, resource.Profile.Defaults, ct)).Access == Access.Allowed,
            "登录后用专属会话复查目标");
        fixture.Fault = "noaccess";
        Check((await registry.Inspect(resource, resource.Profile.Defaults, ct)).Access == Access.Denied,
            "已登录无权不重复登录");
        fixture.Fault = "network";
        await Reject<HttpRequestException>(() => account.Validate(ct));
        Check(account.Account != null, "网络错误不注销账号");
        fixture.Fault = "expired";
        Check(!await account.Validate(ct) && account.Account == null, "身份失效释放授权引用");
        fixture.Fault = "";
        var retryLocal = new LocalData(local.Location("auth-recovery"));
        var retryWorkspace = new Workspace(new WorkspaceFile(retryLocal), new OutputStorage());
        var retryQueue = new DownloadQueue(registry, retryWorkspace, new TemporaryCleanup(retryWorkspace, new TemporaryDirectory()));
        var target = check.Ready.Last().Output with { Path = retryLocal.Location("authorized.mp4") };
        var waitingFile = new Entry(target);
        var other = new Entry(target with { Path = retryLocal.Location("other.mp4") }) { State = Status.Login, LoginSite = "other" };
        var paused = new Entry(target with { Path = retryLocal.Location("paused.mp4") }) { State = Status.Paused };
        var retry = new Job { Title = "授权恢复", Source = source, Site = enabled.Id, Directory = root,
            Files = [waitingFile,other,paused] };
        retryWorkspace.Data.Jobs.Add(retry);
        fixture.Fault = "restricted";
        await RunOne(retryQueue, waitingFile);
        Check(waitingFile.State == Status.Login && waitingFile.RequiredSite == enabled.Id
            && !File.Exists(target.Path), "受限文件进入待登录");
        await account.Login(new Progress<LoginStep>(),ct);
        retryQueue.Authenticated(account.Site);
        await RunOne(retryQueue, waitingFile);
        Check(waitingFile.State == Status.Completed && File.Exists(target.Path) && waitingFile.Output == target
            && other.State == Status.Login && paused.State == Status.Paused, "权限恢复只发布对应文件，其他授权和手动暂停不变");
        account.Logout();
        fixture.Fault = "restricted";
        Check(await bound.Resolve(original,ct) is InputFailure { LoginSite: YouTubeSite.SiteId }, "退出后原身份不可重用");
        fixture.Fault = "replace";
        await selection.RefreshIdentity(site.Id, ct);
        Check(selection.MissingSelections.Any() && selection.Plan(root).Count == 2, "换号后替换项必须确认");
        fixture.Fault = "";
        var batchLocal = new LocalData(local.Location("batch"));
        var batch = new Workspace(new WorkspaceFile(batchLocal), new OutputStorage());
        batch.Data.FilesPerJob = 1;
        batch.Data.MediaToolDirectory = tools;
        var job = new Job { Title = catalog.Title, Source = catalog.Source, Site = catalog.Site, Directory = root,
            Files = check.Ready.Select(x => new Entry(x.Output)).ToList() };
        batch.Data.Jobs.Add(job);
        var batchQueue = new DownloadQueue(registry, batch, new TemporaryCleanup(batch, new TemporaryDirectory()));
        foreach (var entry in job.Files)
        {
            await RunOne(batchQueue, entry);
            Check(entry.State == Status.Completed && File.Exists(entry.Output.Path), "列表发布 " + Path.GetFileName(entry.Output.Path));
        }
        Check(job.Finished != null && Directory.GetFiles(Path.GetDirectoryName(job.Files[0].Output.Path)!, "*.mp4").Length == 3,
            "列表仅发布三份成品，均经 FFprobe");
    }

    // 等待终态落盘后的通知，避免在后台线程尚未登记清理时从测试线程提前启动下一项。
    async Task RunOne(DownloadQueue queue, Entry file)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed()
        {
            if (queue.Idle && file.State is not (Status.Waiting or Status.Running)) done.TrySetResult();
        }
        queue.Changed += Changed;
        try
        {
            queue.Pump();
            await done.Task.WaitAsync(ct);
        }
        finally { queue.Changed -= Changed; }
    }

    async Task Failures()
    {
        foreach (string invalidKind in new[] { "live", "protected", "missing-audio", "wrong-id", "foreign", "no-version" })
        {
            fixture.Fault = invalidKind;
            var failure = await resolver.Resolve(resolver.Prepare(url).Single(), ct);
            Check(failure is InputFailure f && f.LoginSite == null && f.Request.Source.Site == site.Id
                && !f.Reason.Contains("private-value"), "拒绝且不改道 " + invalidKind);
        }
        fixture.Fault = "";
        var disabled = new YouTubeSite(fixture, transfer, media, workspace.Storage, acceptNew: false);
        Check(!disabled.Matches(url) && !disabled.ExtractInputs("分享 " + url).Any()
            && (await disabled.Resolve(source, ct)).Source == source, "停用新输入时已绑定入口可重开");
        var catalog = await site.Resolve(url, ct);
        var selection = new Selection(catalog);
        var file = catalog.Root.File!;
        var spec = selection.For(catalog.Root);
        var info = await site.Inspect(file, spec, ct);
        Check(info.Media!.Qualities!.Single().Limit == 360 && info.Bytes == fixture.Size
            && info.TemporaryBytes == fixture.Size, "仅显示可封装画质，计入两条暂存轨");
        Check((await site.Inspect(file, new(Media: new(Container: "mp4", QualityLimit: 144)), ct))
            .Access == Access.Denied, "上限下无可用流不自动提档");
        var plan = await Preflight.Check(selection, root, sites, workspace, ct);
        var output = plan.Ready.Single().Output;
        Check(plan.RequiredBytes == 2 * fixture.Size && output == selection.Plan(root).Single().Output,
            "预览、预检与空间一致");
        workspace.Data.Jobs.Add(new() { Title = "重复", Site = site.Id, Source = source, Directory = root, Files = [new(output)] });
        Check((await Preflight.Check(selection, root, sites, workspace, ct)).Ready.Count == 0, "重复任务不提交");
        workspace.Data.Jobs.Clear();
        File.WriteAllText(output.Path, "已存在");
        Check((await Preflight.Check(selection, root, sites, workspace, ct)).Renamed.Count == 1, "重名改名");
        File.Delete(output.Path);

        var work = Directory.CreateDirectory(local.Location("isolated")).FullName;
        output = output with { Path = Path.Combine(work, "finished.mp4") };
        Task Run(bool restart = false) => site.Download(output, work, restart, new Progress<Transfer>(), ct);
        foreach (string fault in new[] { "200", "wrong", "short", "redirect-foreign", "redirect-version",
            "redirect-id", "redirect-range", "redirect-missing", "redirect-loop", "redirect-200" })
        {
            fixture.Fault = fault;
            await Reject<InvalidDataException>(() => Run());
            Check(!File.Exists(output.Path) && budget.Active == 0, "不发布且配额释放 " + fault);
        }
        ranges = 1;
        var unstable = Directory.CreateDirectory(local.Location("unstable")).FullName;
        fixture.Starts.Clear();
        fixture.Fault = "short-once";
        var traffic = budget.Bytes;
        var calls = fixture.Items;
        await site.Download(output with { Path = Path.Combine(unstable, "result.mp4") },
            unstable, false, new Progress<Transfer>(), ct);
        Check(fixture.Items == calls + 1 && fixture.Starts.Take(4).SequenceEqual([0L, 0L, 524288L, 524288L])
            && budget.Bytes - traffic > fixture.Size && budget.Active == 0,
            "中途短读自动重试缺块，不重取首块，重复流量仍计费");

        var flaky = Directory.CreateDirectory(local.Location("flaky")).FullName;
        fixture.Starts.Clear();
        fixture.Fault = "large-fails";
        calls = fixture.Items;
        await site.Download(output with { Path = Path.Combine(flaky, "result.mp4") },
            flaky, false, new Progress<Transfer>(), ct);
        Check(fixture.Items == calls + 2 && fixture.Starts.Count(n => n == 0) == 2
            && fixture.Starts.Count(n => n == 524288) == 4 && budget.Active == 0,
            "大分段持续失败，重新解析后按单块续传并完成封装");

        fixture.Fault = "media-rate";
        calls = fixture.Items;
        fixture.Starts.Clear();
        await Reject<SitePauseRequired>(() => Run());
        Check(fixture.Items == calls + 1 && fixture.Starts.Count == 1 && budget.Active == 0,
            "媒体限流立即停止，不触发网络重试或重新解析");

        fixture.Fault = "pause";
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        fixture.Pause = cancel;
        await Reject<OperationCanceledException>(() => site.Download(output, work, false, new Progress<Transfer>(), cancel.Token));
        var state = File.ReadAllText(Path.Combine(work, "picture.mp4.json"));
        Check(!state.Contains("private-value") && !state.Contains("googlevideo") && budget.Active == 0, "暂停保留脱敏断点");
        fixture.Version++;
        await Reject<RestartRequired>(() => Run());
        fixture.Version--;
        fixture.Starts.Clear();
        fixture.Fault = "expire";
        var before = fixture.Items;
        using var fresh = new YouTubeTransfer(budget, new Forward(fixture), () => 1);
        await new YouTubeSite(fixture, fresh, media, workspace.Storage).Download(output, work, false, new Progress<Transfer>(), ct);
        Check(fixture.Items == before + 2 && fixture.Starts.Take(2).All(n => n == 524288)
            && File.Exists(output.Path), "重建处理方后只取缺块，403 释放后刷新，源变化要求确认");
        var requests = fixture.Starts.Count;
        await Run();
        Check(requests == fixture.Starts.Count, "合成重试复用两条已验证输入");
        using (var corrupt = File.OpenWrite(Path.Combine(work, "picture.mp4"))) corrupt.WriteByte(42);
        await Reject<RestartRequired>(() => Run());
        await Run(true);
        Check(fixture.Starts.Count > requests, "损坏断点须明确重下");

        var persisted = new LocalData(local.Location("restart"));
        var initial = new Workspace(new WorkspaceFile(persisted), new OutputStorage());
        var entry = new Entry(output with { Path = persisted.Location("queue.mp4") });
        var job = new Job { Title = catalog.Title, Source = catalog.Source, Site = site.Id,
            Directory = Path.GetDirectoryName(entry.Output.Path)!, Files = [entry] };
        initial.Data.Jobs.Add(job);
        var original = new DownloadQueue(sites, initial, new TemporaryCleanup(initial, new TemporaryDirectory()));
        fixture.Fault = "wait";
        original.Pump();
        await fixture.Waiting.Task.WaitAsync(ct);
        original.Pause(job);
        while (!original.Idle || entry.State == Status.Running) await Task.Delay(20, ct);
        var reloaded = new Workspace(new WorkspaceFile(persisted), new OutputStorage());
        var resumed = new DownloadQueue(sites, reloaded, new TemporaryCleanup(reloaded, new TemporaryDirectory()));
        var saved = resumed.Jobs.Single();
        resumed.Pump();
        Check(saved.State == Status.Paused && !File.Exists(entry.Output.Path), "手动暂停，重载队列不自动下载");
        fixture.Starts.Clear();
        fixture.Fault = "offline";
        calls = fixture.Items;
        resumed.Resume(saved, Status.Paused);
        resumed.Pump();
        while (!resumed.Idle || saved.State == Status.Running) await Task.Delay(20, ct);
        var failed = saved.Files.Single();
        Check(failed.State == Status.Failed && !File.Exists(entry.Output.Path) && budget.Active == 0
            && fixture.Items == calls + 2 && fixture.Starts.Count == 6 && fixture.Starts.All(n => n == 524288)
            && failed.Progress?.Received == fixture.Size - fixture.PictureBytes + 524288,
            "断网有限重试并刷新一次，失败保留已校验进度");
        fixture.Fault = "redirect";
        fixture.MoreFormats = true;
        fixture.Starts.Clear();
        budget.Hosts.Clear();
        Check(resumed.RetryFile(saved.Id, failed.Id) == QueueResult.Applied, "只重试失败文件");
        resumed.Pump();
        while (saved.Finished == null || !resumed.Idle)
        {
            if (saved.State is Status.Failed or Status.Restart) throw new Exception(saved.Files.Single().Error);
            await Task.Delay(20, ct);
        }
        Check(fixture.Starts.Take(2).SequenceEqual([524288L, 524288L])
            && budget.Hosts.Take(2).SequenceEqual(["test.googlevideo.com", "next.googlevideo.com"])
            && budget.Hosts.Count(h => h == "test.googlevideo.com") == 1
            && budget.Active == 0 && File.Exists(entry.Output.Path),
            "重试遇到新增高画质仍按原轨续传，302 跨主机重新申请配额并复用已校验地址");
        fixture.MoreFormats = false;
        ranges = 2;
        var parallel = Directory.CreateDirectory(local.Location("parallel")).FullName;
        var parallelOutput = output with { Path = Path.Combine(parallel, "result.mp4") };
        fixture.Fault = "out-of-order";
        using var early = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var run = site.Download(parallelOutput, parallel, false, new Progress<Transfer>(), early.Token);
        var point = Path.Combine(parallel, "picture.mp4.json");
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        bool LaterBlocksSaved()
        {
            if (!File.Exists(point)) return false;
            using var state = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(point));
            var hashes = state.RootElement.GetProperty("Hashes").EnumerateArray().ToArray();
            return hashes.Length == (fixture.PictureBytes + 524287) / 524288
                && hashes[0].GetString() == null && hashes.Skip(1).All(x => x.GetString() != null);
        }
        while (!LaterBlocksSaved()) await Task.Delay(20, bound.Token);
        early.Cancel();
        await Reject<OperationCanceledException>(() => run);
        Check(budget.Active == 0 && !File.Exists(parallelOutput.Path), "后块先完成，暂停释放所有响应");
        fixture.Starts.Clear();
        fixture.Fault = "";
        await site.Download(parallelOutput, parallel, false, new Progress<Transfer>(), ct);
        Check(fixture.Starts.SequenceEqual([0L]) && File.Exists(parallelOutput.Path),
            "并发音视频乱序续传只补首块，完成后校验发布");
        fixture.Fault = "tag-change";
        var changed = Directory.CreateDirectory(local.Location("etag")).FullName;
        await Reject<RestartRequired>(() => site.Download(output with { Path = Path.Combine(changed, "tag.mp4") },
            changed, false, new Progress<Transfer>(), ct));
        Check(!File.Exists(Path.Combine(changed, "tag.mp4")) && budget.Active == 0,
            "并发分块收到不同强 ETag 时不发布");
        fixture.Fault = "";
        var disguised = Directory.CreateDirectory(local.Location("disguised")).FullName;
        fixture.Disguised = await File.ReadAllBytesAsync(entry.Output.Path, ct);
        var invalid = output with { Path = Path.Combine(disguised, "result.mp4") };
        try
        {
            await Reject<InvalidDataException>(() => site.Download(invalid, disguised, false, new Progress<Transfer>(), ct));
            Check(!File.Exists(invalid.Path), "误标为独立视频的合轨 MP4 在封装前被拒绝");
        }
        finally { fixture.Disguised = null; }
    }

    void Desktop()
    {
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions
            { UseHeadlessDrawing = false }).SetupWithoutStarting();
        var window = new MainWindow(sites, queue, workspace, media, resolver, bandwidth, temp, new(new ManifestFiles(local)))
            { Width = 1280, Height = 850 };
        window.Show();
        IEnumerable<T> Controls<T>() where T : Control =>
            window.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);
        void Until(Func<bool> predicate, string action, int seconds = 90)
        {
            var elapsed = Stopwatch.StartNew();
            do
            {
                Dispatcher.UIThread.RunJobs();
                if (predicate()) return;
                if (queue.Jobs.FirstOrDefault()?.Files.First() is { State: Status.Failed or Status.Restart } failed)
                    throw new Exception(failed.Error);
                Thread.Sleep(15);
            } while (elapsed.Elapsed.TotalSeconds < seconds);
            throw new Exception(action + " 超时 " + string.Join(" ", Controls<TextBlock>().Select(t => t.Text)
                .Where(s => s != null && !s.Contains("http")).TakeLast(18)));
        }
        void Click(string name)
        {
            Button? button = null;
            Until(() => (button = Controls<Button>().FirstOrDefault(b => b.IsEffectivelyEnabled
                && AutomationProperties.GetName(b) == name)) != null, name);
            button!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
        ComboBox? Quality() => Controls<ComboBox>().FirstOrDefault(c => c.Items.Cast<object>().Contains("最佳可用"));
        try
        {
            Controls<TextBox>().First().Text = url;
            Click("解析链接");
            Until(() => Quality()?.ItemCount > 1, "解析画质");
            var quality = (string)Quality()!.Items[1]!;
            Quality()!.SelectedIndex = 1;
            Click("更多媒体选项");
            Until(() => Controls<ComboBox>().Any(c => c.Items.Cast<object>().Contains("MP4")), "容器");
            Click("切换主题");
            window.Width = 900;
            window.Height = 640;
            Click("存入资源库");
            Click("加入队列");
            Until(() => queue.Jobs.SingleOrDefault()?.Finished != null && queue.Idle, "队列发布", 160);
            var job = queue.Jobs.Single();
            var result = job.Files.Single().Output;
            Check(job.Source == source && job.Site == site.Id && result.Options.Media?.QualityLimit > 0
                && Path.GetDirectoryName(result.Path) == root && File.Exists(result.Path)
                && budget.Active == 0 && budget.Bytes > 0, $"桌面 → {quality} MP4 → 队列 → FFprobe → 发布 {new FileInfo(result.Path).Length} bytes");
            var snapshot = File.ReadAllText(local.Location("workspace.json"));
            Check(!snapshot.Contains("private-value") && !snapshot.Contains("googlevideo")
                && new Workspace(new WorkspaceFile(local), new OutputStorage()).Data.Jobs.Single().Files.Single().Output == result, "快照仅保留规范入口、稳定键及确认规格");
            Click("历史记录");
            Click("再次下载");
            Until(() => Quality()?.SelectedItem?.ToString() == quality, "恢复画质");
            Click("返回");
            Click("资源库");
            Click("选择下载内容");
            Until(() => Quality()?.ItemCount > 1, "重开资源库");
            Check(workspace.Data.Library.Single().Source == source, "历史规格与收藏重开");
            if (!live)
            {
                Click("返回");
                var group = new Job { Title = "并发测试", Source = source, Site = site.Id, Directory = root,
                    Files = Enumerable.Range(1, 3).Select(i => new Entry(result with {
                        File = new(site.Id, "v1:video:" + Fixture.Id(i)),
                        Path = Path.Combine(root, $"parallel-{i}.mp4")
                    })).ToList() };
                bandwidth.Configure(4, 0, 4);
                workspace.Data.Jobs.Add(group);
                fixture.Fault = "wait";
                var atStart = fixture.Items;
                queue.Pump();
                queue.Pump();
                Check(group.Files.Select(f => f.State).SequenceEqual([Status.Running, Status.Running, Status.Waiting]),
                    "同一任务同时执行两个文件，重复调度不会重入");
                Until(() => group.Files.Take(2).All(f => f.Progress?.Received > 0), "两个文件并行传输", 15);
                Check(fixture.Items == atStart + 2, "下载位已满时第三条不取址");
                queue.Pause(group);
                Until(() => queue.Idle && group.Files.All(f => f.State == Status.Paused), "整组暂停", 15);
                Check(budget.Active == 0, "整组暂停后释放配额");
                fixture.Fault = "";
                queue.Resume(group, Status.Paused);
                Until(() => group.Finished != null && queue.Idle, "并行发布", 30);
                Check(group.Files.All(f => f.State == Status.Completed && File.Exists(f.Output.Path))
                    && workspace.Data.PendingCleanup.Count == 0, "整组恢复自动补位，三份独立发布并完成清理");
                workspace.Data.SiteDownloadLimits[site.Id] = 1;
                var limited = new Job { Title = "限流测试", Source = source, Site = site.Id, Directory = root,
                    Files = group.Files.Select(f => new Entry(f.Output with { Path = f.Output.Path + ".new.mp4" })).ToList() };
                workspace.Data.Jobs.Add(limited);
                foreach (var fault in new[] { "challenge", "rate" })
                {
                    fixture.Fault = fault;
                    var start = fixture.Items;
                    if (limited.State == Status.Paused) queue.Resume(limited, Status.Paused);
                    queue.Pump();
                    Until(() => queue.Idle && limited.Files.All(f => f.State == Status.Paused), "站点暂停", 10);
                    var copy = new Workspace(new WorkspaceFile(local), new OutputStorage()).Jobs.Last();
                    Check(fixture.Items == start + 1 && copy.Files.All(f => f.State == Status.Paused &&
                        f.Error.Contains(fault == "challenge" ? "官网" : "频率")), "站点暂停不继续扫描，重启保留原因 " + fault);
                }
            }
        }
        finally { window.Close(); Dispatcher.UIThread.RunJobs(); }
    }
}
finally { folder.Delete(true); }

static void Check(bool ok, string description)
{
    if (!ok) throw new Exception(description);
    Console.WriteLine("PASS " + description);
}

static async Task Reject<T>(Func<Task> run) where T : Exception
{
    try { await run(); }
    catch (T) { return; }
    throw new Exception("应拒绝 " + typeof(T).Name);
}

sealed class Meter(ITransferBudget inner) : ITransferBudget
{
    public int Active;
    public List<string> Hosts = [];
    public long Bytes;
    public int MiB => inner.MiB;
    public async Task<IDisposable> Acquire(string host, CancellationToken ct, TransferPurpose purpose)
    {
        var lease = await inner.Acquire(host, ct, purpose);
        lock (Hosts) Hosts.Add(host);
        Interlocked.Increment(ref Active);
        return new Release(() => { Interlocked.Decrement(ref Active); lease.Dispose(); });
    }
    public Task Wait(int bytes, CancellationToken ct) { Interlocked.Add(ref Bytes, bytes); return inner.Wait(bytes, ct); }
    sealed class Release(Action action) : IDisposable { public void Dispose() => action(); }
}

sealed class Forward(HttpMessageHandler handler) : DelegatingHandler(handler);

sealed class Fixture : HttpMessageHandler, IMediaExtractor
{
    private byte[] video = [], audio = [];
    public byte[]? Disguised;
    public long Size => video.Length + audio.Length;
    public long PictureBytes => video.Length;
    public int Version = 1, Items;
    public bool MoreFormats;
    public string Fault = "";
    public CancellationTokenSource? Pause;
    public TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public List<long> Starts = [];
    public async Task Generate(string tools, string root, CancellationToken ct)
    {
        using var ffmpeg = Process.Start(new ProcessStartInfo(Path.Combine(tools, "ffmpeg.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = {
                "-v", "error", "-nostdin", "-f", "lavfi", "-i", "testsrc2=size=640x360:duration=18",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=18",
                "-map", "0:v", "-c:v", "libx264", "-preset", "ultrafast", Path.Combine(root,"src.mp4"),
                "-map", "1:a", "-c:a", "aac", Path.Combine(root,"src.m4a")
            }
        })!;
        await ffmpeg.WaitForExitAsync(ct);
        video = File.ReadAllBytes(Path.Combine(root, "src.mp4"));
        audio = File.ReadAllBytes(Path.Combine(root, "src.m4a"));
    }
    public Task<ToolVersions> Probe(CancellationToken ct) => throw new NotSupportedException();
    public static string Id(int n) => $"test{n:D7}";
    public Task<MediaPage> Page(ExtractionScope scope, Uri page, int offset, int count, CancellationToken ct)
    {
        if (offset > 0 && Fault == "second") throw new LoginRequired("授权");
        var total = Fault == "missing-title" ? 70 : 100;
        var rows = Enumerable.Range(1, total).Skip(offset).Take(count).Select(n => new MediaSummary(
            Id(n == 100 ? 1 : n == 5 && Fault == "replace" || n == 99 && Fault == "drift" ? 101 : n),
            n == 70 && Fault == "missing-title" ? null : n == 99 && Fault == "hidden-boundary" ? " " :
            n == 5 ? "第五项" : $"第{n}项")).ToArray();
        return Task.FromResult(new MediaPage(rows, offset + count < total ? offset + count : null,
            Fault == "hidden-boundary" ? null : "示例课程"));
    }
    public Task<PlaybackItem> Item(ExtractionScope scope, Uri page, CancellationToken ct)
    {
        Interlocked.Increment(ref Items);
        if (Fault == "challenge") throw new ExtractionException(ExtractionError.Challenge);
        if (Fault == "rate") throw new ExtractionException(ExtractionError.RateLimited);
        if (Fault is "restricted" or "noaccess" || Fault == "one-denied" && page.Query.EndsWith(Id(2)))
            throw new ExtractionException(ExtractionError.Restricted);
        if (scope.Extractor != "Youtube" || page.Query.Contains("private-value")) throw new Exception("请求越界");
        PlaybackTrack T(bool picture, bool full = false, bool drm = false, bool higher = false)
        {
            var size = picture ? (Disguised ?? video).Length : audio.Length;
            var domain = Fault == "foreign" ? "googlevideo.com.example" : "test.googlevideo.com";
            var version = Fault == "no-version" ? "" : Version.ToString();
            return new() {
                Address = new($"https://{domain}/videoplayback?itag={(higher ? 3 : picture ? 1 : 2)}&clen={size}&lmt={version}&id=stable&sig=private-value"),
                Protocol = "https", Bytes = size, Video = picture ? "avc1.42" : "none",
                Audio = picture && !full ? "none" : "mp4a.40.2", Protected = drm || Fault == "protected",
                Width = picture ? 640 : null, Height = picture ? (drm || full || higher ? 480 : 360) : null
            };
        }
        return Task.FromResult(new PlaybackItem(Fault == "wrong-id" ? Id(77) : page.Query[3..],
            "离线测试片", 18, Fault == "live" ? "is_live" : "not_live",
            Fault == "missing-audio" ? [T(true), T(true,true)] : MoreFormats ? [T(true, higher: true), T(true), T(false)]
            : [T(true, true), T(true, drm: true), T(true), T(false)]));
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var bytes = request.RequestUri!.Query.Contains("itag=1") ? Disguised ?? video : audio;
        var range = request.Headers.Range!.Ranges.Single();
        var start = (int)range.From!.Value;
        var end = (int)range.To!.Value;
        lock (Starts) Starts.Add(start);
        if (Fault.StartsWith("redirect"))
        {
            if (request.Headers.Authorization != null || request.Headers.Contains("Cookie"))
                throw new Exception("跳转携带身份");
            if (request.RequestUri.Host == "test.googlevideo.com" || Fault == "redirect-loop")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                var to = request.RequestUri.AbsoluteUri.Replace("test.googlevideo.com", "next.googlevideo.com");
                if (Fault != "redirect-missing")
                    redirect.Headers.Location = new Uri(Fault switch
                    {
                        "redirect-foreign" => to.Replace("next.googlevideo.com", "next.googlevideo.com.invalid"),
                        "redirect-version" => to.Replace("lmt=", "lmt=9"),
                        "redirect-id" => to.Replace("id=stable", "id=other"),
                        "redirect-range" => to + "&range=0-100",
                        "redirect-loop" => to + "&hop=next",
                        _ => to
                    });
                return Task.FromResult(redirect);
            }
            if (request.RequestUri.Host != "next.googlevideo.com")
                throw new Exception("越界跳转");
        }
        if (Fault == "out-of-order" && start == 0 && request.RequestUri.Query.Contains("itag=1"))
            return WaitUntilCancelled(ct);
        if (Fault == "wait" && start > 0)
        {
            Waiting.TrySetResult();
            return WaitUntilCancelled(ct);
        }
        if (Fault == "pause" && start > 0) { Pause!.Cancel(); ct.ThrowIfCancellationRequested(); }
        if (Fault == "expire") { Fault = ""; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)); }
        if (Fault == "offline") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestTimeout));
        if (Fault == "media-rate") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        if (Fault == "large-fails" && end - start + 1 > 524288)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var shortRead = Fault == "short" || Fault == "short-once" && start > 0;
        if (shortRead && Fault == "short-once") Fault = "";
        var result = new HttpResponseMessage(Fault is "200" or "redirect-200" ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(bytes, start, end - start + (shortRead ? 0 : 1))
        };
        if (Fault == "tag-change")
            result.Headers.ETag = new EntityTagHeaderValue(start == 0 ? "\"first\"" : "\"second\"");
        result.Content.Headers.ContentLength = end - start + 1;
        result.Content.Headers.ContentRange = new ContentRangeHeaderValue(Fault == "wrong" ? start + 1 : start, end, bytes.Length);
        return Task.FromResult(result);
    }

    private static async Task<HttpResponseMessage> WaitUntilCancelled(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        throw new InvalidOperationException();
    }
}

sealed class Session(Fixture fixture) : IYouTubeSession
{
    public Task<bool> Verify(CancellationToken token) => fixture.Fault == "network"
        ? throw new HttpRequestException() : Task.FromResult(fixture.Fault != "expired");
    public Task<PlaybackItem> Item(Uri page, CancellationToken token)
    {
        if (fixture.Fault == "restricted") fixture.Fault = "";
        return fixture.Item(new("Youtube", []), page, token);
    }
    public Task<MediaPage> Page(Uri page, int offset, int count, CancellationToken token) =>
        fixture.Page(new("YoutubeTab", []), page, offset, count, token);
    public bool Disposed { get; private set; }
    public void Dispose() => Disposed = true;
}
