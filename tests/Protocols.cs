#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using VideoDownload.Core;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;

static void Check(bool condition, string name)
{
    if (!condition)
        throw new Exception(name);
    Console.WriteLine("PASS " + name);
}

static Selection Session(Node root, Settings? settings = null) =>
    new(new Catalog("library", "会议", "sample", null, root, null, [root.Id], [], []), settings);

static Node Item(string id, Resource file, string? title = null) =>
    new(id, title ?? id) { File = file };

var dir = Directory.CreateTempSubdirectory("shiliu-protocols-").FullName;
var local = new LocalData(dir);
try
{
    var lecture = new Output(new("talks", "talk-1"), "lecture.mp4", new(Media: new(QualityLimit: 720)))
        { OptionScope = "talks/video/lecture" };
    var json = System.Text.Json.JsonSerializer.Serialize(lecture);
    Check(json.Contains("\"QualityLimit\":720") && !json.Contains("MaxHeight")
        && System.Text.Json.JsonSerializer.Deserialize<Output>(json) == lecture,
        "当前画质上限按 QualityLimit 写入并在原作用域恢复");
    var incomplete = System.Text.Json.Nodes.JsonNode.Parse(json)!;
    incomplete["Options"]!["Media"]!.AsObject().Remove("QualityLimit");
    try { System.Text.Json.JsonSerializer.Deserialize<Output>(incomplete); throw new Exception("不应默认为最佳画质"); }
    catch (System.Text.Json.JsonException) { Console.WriteLine("PASS 画质字段缺失时拒绝静默改变任务规格"); }
    var workspace = new Workspace(new WorkspaceFile(local), new OutputStorage());
    Check(workspace.Data.Jobs.Count == 0 && workspace.Data.ProfilePreferences.Count == 0,
        "新工作区没有任务和分组偏好");

    var tables = new OutputProfile("data", Formats: [
        new("csv", "表格", "csv"), new("json", "结构化数据", "json")]);
    var data = new Resource("docs", "d1", "资料", "csv", "1", "场", TypeId: "data") { Profile = tables };
    var pdf = new Resource("docs", "pdf", "资料", "pdf", "1", "场", TypeId: "handout");
    {
        var left = new Node("left", "第一章") { Children = { Item("x", pdf) } };
        var right = new Node("right", "第二章") { Children = { Item("x", pdf with { Key = "other" }) } };
        var chapters = new Node("chapters", "课程") { Children = { left, right } };
        try { Session(chapters); throw new Exception("允许了跨分支重复位置"); }
        catch (InvalidDataException e) { Check(e.Message.Contains("重复节点"), "初始静态树拒绝跨分支重复位置"); }
        right.Children.Clear();
        bool collision = true;
        right.LoadPage = _ => Task.FromResult(new ChildPage([new("section", "节")
        {
            Children = { Item(collision ? "x" : "y", pdf) }
        }]));
        var collisionSession = Session(chapters);
        try { await collisionSession.Expand(right, default); throw new Exception("发布了冲突页"); }
        catch (InvalidDataException) { }
        Check(right.State == LoadState.Failed && right.Children.Count == 0
            && collisionSession.Plan(dir).Single().Node.Id == "x", "动态页后代冲突时不发布部分目录");
        collision = false;
        await collisionSession.Expand(right, default);
        collisionSession.Select("right");
        Check(collisionSession.Plan(dir).Single().Node.Id == "y", "冲突后可重试，同资源在独立位置可单选");
        right.Children.Add(Item("x", pdf));
        try { await Preflight.Check(collisionSession, dir, new Sites([], []), workspace, default);
            throw new Exception("手工修改后仍可错交"); }
        catch (InvalidDataException e) { Check(e.Message.Contains("重复节点"), "绕过加载器改树也不能静默错交"); }
    }
    {
        var id = "lesson";
        var branch = new Node("series", "系列")
        {
            RefreshOnIdentityChange = true,
            LoadPage = _ => Task.FromResult(new ChildPage([Item(id, pdf)]))
        };
        var series = Session(new("catalog", "目录") { Children = { Item("static", pdf), branch } });
        await series.Expand(branch, default);
        var old = branch.Children.Single();
        id = "static";
        try { await series.RefreshIdentity("library", default); throw new Exception("允许换号覆盖静态项"); }
        catch (InvalidDataException) { }
        Check(branch.Children.Single() == old && series.Plan(dir).Single().Node.Id == "static",
            "换号冲突不发布新页，旧页仅保留供恢复");
        id = "lesson";
        await series.Expand(branch, default);
        Check(branch.Children.Single() != old && series.Plan(dir).Count == 2, "刷新原位置允许复用被替换子树 ID");
    }
    {
        var repeat = false;
        var directory = new Node("paged-docs", "目录")
        {
            RefreshOnIdentityChange = true,
            LoadPage = _ => Task.FromResult(new ChildPage([Item("first", pdf)],
                _ => Task.FromResult(new ChildPage([Item(repeat ? "first" : "second", pdf)]))))
        };
        var session = Session(directory);
        await session.ResolveSelected(default);
        repeat = true;
        try { await session.RefreshIdentity("library", default); throw new Exception("允许了跨页重复位置"); }
        catch (InvalidDataException) { }
        Check(directory.State == LoadState.Failed && directory.Children.Count == 2 && session.Plan(dir).Count == 0,
            "重放时跨页重复不能发布半份目录");
        repeat = false;
        await session.Expand(directory, default);
        Check(session.Plan(dir).Count == 2, "跨页冲突重试仍从首页重新发布");
    }
    {
        bool swap = false, fail = false, duplicate = false;
        Node Shelf(string id, bool left) => new(id, id)
        {
            RefreshOnIdentityChange = true,
            LoadPage = _ =>
            {
                if (!left && fail) throw new IOException("书架不可用");
                var key = duplicate || (left ^ swap) ? "x" : "y";
                return Task.FromResult(new ChildPage([Item(key, pdf with { Key = key })]));
            }
        };
        var firstShelf = Shelf("a", true);
        var secondShelf = Shelf("b", false);
        var shelvesSession = Session(new("shelf", "书架") { Children = { firstShelf, secondShelf } });
        await shelvesSession.ResolveSelected(default);
        swap = true;
        await shelvesSession.RefreshIdentity("library", default);
        Check(shelvesSession.Plan(dir).Select(p => p.Node.Id).SequenceEqual(["y", "x"]),
            "换号后两个独立加载器可互换位置，旧身份不占用新页 ID");
        swap = false;
        fail = true;
        try { await shelvesSession.RefreshIdentity("library", default); throw new Exception("未隔离失败分支"); }
        catch (IOException) { }
        Check(shelvesSession.Plan(dir).Single().Node.Id == "x" && secondShelf.State == LoadState.Failed,
            "单支换入另一支原位置时，刷新失败的旧行不能进入计划");
        fail = false;
        duplicate = true;
        try { await shelvesSession.ResolveSelected(default); throw new Exception("放行了真实冲突"); }
        catch (InvalidDataException) { }
        Check(shelvesSession.Plan(dir).Single().Node.Id == "x", "重试不能覆盖已发布的同身份位置");
        duplicate = false;
        await shelvesSession.ResolveSelected(default);
        Check(shelvesSession.Plan(dir).Count == 2, "修正冲突后重试可以补齐两支");
        shelvesSession.Select();
        var originalX = firstShelf.Children.Single();
        shelvesSession.Toggle(originalX, true);
        shelvesSession.Toggle(originalX, true, self: true);
        swap = true;
        await shelvesSession.RefreshIdentity("library", default);
        await shelvesSession.Expand(secondShelf, default);
        Check(shelvesSession.Plan(dir).Single().Node == secondShelf.Children.Single()
            && shelvesSession.MissingSelections.SequenceEqual(["x"]),
            "互换后单文件按稳定引用恢复，原路径整枝仍提示缺失");
    }
    var audio = new Resource("tapes", "record", "录音", "m4a", "1", "场", TypeId: "sound")
    {
        Profile = new("recording", Media: new([new(MediaMode.Audio,
                NativeFiles: [new("AAC", "AAC", "m4a"), new("FLAC", "无损", "flac")])])),
    };
    var a = Item("a", data);
    var captions = new Resource("docs", "text", "字幕", "srt", "1", "场", TypeId: "caption")
    {
        Profile = new("captions", Formats: [new("srt", "字幕", "srt"), new("ass", "字幕", "ass")]),
    };
    var language = Session(Item("en", captions));
    language.SetBatch(captions, new(Format: "ass"));
    Check(language.Plan(dir).Single().Output.Path.EndsWith(".ass"), "同名格式按标识选择后缀");
    var initial = new Settings { DefaultOptions = new(Media: new(MediaMode.Audio, Audio: "FLAC")) };
    Check(Session(Item("audio", audio), initial).Plan(dir).Single().Output.Path.EndsWith(".flac"),
        "全局默认按适用能力回填");
    initial.ProfilePreferences[OptionGroup.For(audio).PreferenceKey] = new(Media: new(MediaMode.Audio, Audio: "AAC"));
    Check(Session(Item("audio", audio), initial).Plan(dir).Single().Output.Path.EndsWith(".m4a"),
        "分组偏好优先于全局默认");
    var b = Item("b", data with { Key = "d2", Type = "新文案" });
    var c = Item("c", audio);
    var root = new Node("root", "混合来源");
    root.Children.AddRange([a, b, c, Item("handout", pdf)]);
    var s = Session(root, workspace.Data);
    s.Enable(data.Kind, false);
    Check(s.Plan(dir).Select(p => p.Node.Id).SequenceEqual(["c", "handout"]),
        "同名不同类型独立开关，改名保持开关");
    Check(Selection.Counts([data, audio]).Single() == "2 场"
        && Selection.Counts([data with { CountScope = "meeting" }, audio with { CountScope = "meeting" }]).Single() == "1 场",
        "局部编号隔离和显式跨站计数");
    s.Enable(data.Kind, true);
    s.SetBatch(data, new(Format: "json"));
    s.Override(b, new(Format: "csv"));
    s.SetBatch(audio, new(Media: new(MediaMode.Audio, 1080, "HEVC", Audio: "FLAC")));
    var plan = s.Plan(dir);
    Check(plan.Select(p => Path.GetExtension(p.Output.Path)).SequenceEqual([".json", ".csv", ".flac", ".pdf"])
        && s.For(c).Media!.Codec == "" && s.For(c).Media!.QualityLimit == 0 && s.For(c).Media!.Container == "",
        "固定讲义、纯音频、数据格式及逐文件覆盖互不影响");
    s.Remember(plan.Select(p => p.Node));
    workspace.Save();
    var reopened = Session(root, new Workspace(new WorkspaceFile(local), new OutputStorage()).Data);
    Check(reopened.For(b).Format == "json" && reopened.For(c).Media!.Audio == "FLAC", "按站点、类型和配置组保存批量偏好");
    reopened.Restore(plan.Select(p => p.Output));
    reopened.SetBatch(data, new(Format: "json"));
    Check(reopened.For(b).Format == "csv", "按稳定引用回填文件规格");
    reopened.Override(b, null);
    Check(reopened.For(b).Format == "json", "明确恢复统一设置");
    var recordingSettings = new Settings();
    var exact = new Options(Media: new(MediaMode.Audio, Audio: "AAC", AudioTrack: "rec-1-local"));
    recordingSettings.ProfilePreferences[OptionGroup.For(audio).PreferenceKey] = exact;
    var other = Item("rec-2", audio with { Key = "record-2" });
    var recordings = Session(new Node("tracks", "访谈") { Children = { c, other } }, recordingSettings);
    Check(recordings.For(other).Media!.AudioTrack == "", "读取旧分组偏好时隔离录音专属音轨");
    recordings.SetBatch(audio, exact);
    recordings.Override(c, exact);
    var tracks = recordings.Plan(dir).Select(p => p.Output).ToArray();
    recordings.Remember([c, other]);
    var recovered = Session(recordings.Catalog.Root, recordingSettings);
    Check(tracks[0].Options == exact && tracks[1].Options.Media is { Audio: "AAC", AudioTrack: "" }
        && recordingSettings.ProfilePreferences.Values.Single().Media!.AudioTrack == ""
        && recovered.Restore(tracks) && recovered.For(c) == exact && recovered.For(other).Media!.AudioTrack == "",
        "单文件音轨只随对应资源恢复，不进入统一设置和长期偏好");
    var attempts = 0;
    Task<ChildPage> Next(CancellationToken ct)
    {
        if (++attempts == 1)
            throw new IOException("模拟分页失败");
        return Task.FromResult(new ChildPage([b, Item("late", pdf with { Default = false })]));
    }
    var paged = new Node("pages", "分页") { LoadPage = _ => Task.FromResult(new ChildPage([a], Next)) };
    var pagedSelection = Session(paged);
    Check(paged.State == LoadState.Unloaded, "分页初始状态");
    await paged.Expand(default);
    Check(paged.State == LoadState.Partial && paged.HasMore, "首批可见并保留游标");
    pagedSelection.Toggle(a, false, true);
    try { await pagedSelection.ResolveSelected(default); }
    catch (IOException) { }
    Check(paged.State == LoadState.Failed && paged.Children.Count == 1, "失败保留前页");
    await pagedSelection.ResolveSelected(default);
    Check(paged.State == LoadState.Complete && paged.Children.Count == 3
        && pagedSelection.Plan(dir).Single().Node == b, "分页继承、例外和迟到类型的默认开关");
    var waiting = new TaskCompletionSource<ChildPage>();
    var delayed = new Node("wait", "取消") { LoadPage = _ => waiting.Task };
    using var cancel = new CancellationTokenSource();
    var reading = delayed.Expand(cancel.Token);
    var secondRead = delayed.Expand(default);
    Check(delayed.State == LoadState.Loading, "正在加载");
    cancel.Cancel();
    waiting.SetResult(new([a]));
    try { await Task.WhenAll(reading, secondRead); }
    catch (OperationCanceledException) { }
    Check(delayed.Children.Count == 0 && delayed.HasMore, "取消后忽略迟到的分页结果");
    var blocked = new Node("secret", "附件")
    {
        LoaderSite = "tapes", OptionalTypes = [new(audio.Kind, "录音", false)],
        LoadPage = _ => throw new LoginRequired("登录"),
    };
    var mixed = Session(blocked);
    await mixed.ResolveSelected(default);
    Check(blocked.State == LoadState.Unloaded, "关闭的附件不触发鉴权");
    mixed.Enable(audio.Kind, true);
    try { await mixed.ResolveSelected(default); throw new Exception("应要求登录"); }
    catch (LoginRequired e) { Check(e.Site == "tapes", "分支登录指向实际处理方"); }

    var docs = new Provider("docs");
    var tapes = new Provider("tapes") { Result = new(Access.Required, "验证录音账号") };
    var sites = new Sites([docs, tapes], []);
    Task<Preflight> Inspect(Selection session) => Preflight.Check(session, dir, sites, workspace, default);
    var plain = await Preflight.Check(Session(Item("plain", pdf)), dir, new Sites([docs], []), workspace, default);
    Check(plain.Ready.Single().Output.Options == new Options() && plain.LoginSites.Count == 0,
        "仅注册无账号的文档站点即可预检固定 PDF");

    foreach (var parallel in new[] { false, true })
    {
        int activeChecks = 0, peak = 0;
        workspace.Data.InspectionParallel = 2;
        var booklets = new Provider("docs") { SupportsParallelInspection = parallel };
        booklets.Inspection = async (item, token) =>
        {
            peak = Math.Max(peak, Interlocked.Increment(ref activeChecks));
            await Task.Delay(item.Key == "first" ? 45 : 10, token);
            Interlocked.Decrement(ref activeChecks);
            return item.Key == "second" ? new(Access.Denied, "未授权") : new();
        };
        var selected = Session(new Node("guides", "说明书") { Children = {
            Item("one", pdf with { Key = "first" }), Item("two", pdf with { Key = "second" }),
            Item("three", pdf with { Key = "third" }) } });
        var steps = new List<int>();
        var report = await Preflight.Check(selected, dir, new Sites([booklets], []), workspace, default,
            (done, total, _) => steps.Add(total == 3 ? done : -1));
        Check(peak == (parallel ? 2 : 1) && steps.SequenceEqual([0, 1, 2, 3])
            && report.Ready.Select(x => x.Node.Id).SequenceEqual(["one", "three"])
            && report.Problems.Single().Contains("未授权"), $"说明书按处理方声明核对，进度和权限保持原序 {parallel}");
    }

    workspace.Data.InspectionParallel = 4;
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var guides = new Provider("docs") { SupportsParallelInspection = true };
        int guideStarts = 0;
        guides.Inspection = async (item, token) =>
        {
            Interlocked.Increment(ref guideStarts);
            if (item.Key == "doc-1") await Task.Delay(20, token);
            else await release.Task.WaitAsync(token);
            return new();
        };
        var rootNode = new Node("booklets", "说明书");
        for (int i = 0; i < 69; i++) rootNode.Children.Add(Item($"doc-{i}", pdf with { Key = $"doc-{i}" }));
        var selection = Session(rootNode);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pendingCheck = Preflight.Check(selection, dir, new Sites([guides], []), workspace, limit.Token);
        while (Volatile.Read(ref guideStarts) < 5) await Task.Delay(5, limit.Token);
        Check(guideStarts == 5 && !pendingCheck.IsCompleted, "四个核对槽中一个完成即补位，不等待首项");
        release.SetResult();
        var report = await pendingCheck;
        Check(guideStarts == 69 && report.Ready.Select(x => x.Node).SequenceEqual(rootNode.Children),
            "69 份说明书并行核对后保持提交顺序");
    }
    {
        var stable = new Provider("docs") { StableOutputs = true, SupportsParallelDownloads = true };
        int calls = 0;
        stable.Inspection = (_, _) => { calls++; return Task.FromResult(new Availability()); };
        var registry = new Sites([stable], []);
        var deferred = Session(Item("deferred", pdf with { InspectOnDownload = true }));
        var offline = await Preflight.Check(deferred, dir, registry, workspace, default);
        Check(offline is { UnknownSizes: 1, Ready.Count: 1 } && calls == 0
            && offline.Ready[0].Output.Path.EndsWith(".pdf"), "独立资料站仅执行时查权限，预检仍确认固定后缀");
        var existing = plain.Ready.Single().Output with { Path = Path.Combine(dir, "stored.pdf") };
        File.WriteAllText(existing.Path, "test");
        var saved = new Entry(existing) { Length = 4, State = Status.Completed, PublishedWriteUtc = File.GetLastWriteTimeUtc(existing.Path) };
        var second = new Entry(existing with { File = new("docs", "other") }) { State = Status.Paused };
        var bundle = new Job { Directory = dir, Site = "library", Source = "guides", Title = "指南", Files = [saved, second] };
        workspace.Data.Jobs.Add(bundle);
        var selected = Session(new Node("guides", "说明书") { Children = {
            Item("one", pdf with { DeferSample = true }), Item("two", pdf with { Key = "other" }) } });
        Task<Preflight> CheckGuides() => Preflight.Check(selected, dir, registry, workspace, default);
        var repeated = await CheckGuides();
        Check(repeated is { Downloaded: 1, Queued: 1 } && repeated.Ready.Count == 0 && calls == 0,
            "稳定文档跨目录跳过已有成品和已暂停文件，不重复请求");
        var commits = new DownloadQueue(registry, workspace, new TemporaryCleanup(workspace, new TemporaryDirectory()));
        var mix = Session(new Node("mix", "资料") { Children = {
            Item("one", pdf), Item("two", pdf with { Key = "other" }), Item("three", pdf with { Key = "fresh" }) } });
        var check = await Preflight.Check(mix, dir, registry, workspace, default);
        Check(check is { Downloaded: 1, Queued: 1, Ready.Count: 1 }, "清单同时包含成品、已有任务和待加入文件");
        var movedPath = existing.Path + ".moved";
        File.Move(existing.Path, movedPath);
        Check(commits.CommitSelection(mix, check, dir) == QueueResult.Stale && mix.Plan(dir).Count == 3,
            "确认期间成品被移走须重新预检，不锁定待提交文件");
        File.Move(movedPath, existing.Path);
        second.State = Status.Skipped;
        Check(commits.CommitSelection(mix, check, dir) == QueueResult.Stale, "确认期间原队列项跳过须重新预检");
        second.State = Status.Paused;
        Check(commits.CommitSelection(mix, check, dir) == QueueResult.Applied
            && workspace.Jobs.Last().Files.Single().Output.File.Key == "fresh", "命中仍有效时只提交新文件");
        workspace.Data.Jobs.RemoveAt(workspace.Jobs.Count - 1);
        workspace.Data.SkipDownloaded = false;
        Check((await CheckGuides()).Ready.Count == 1, "关闭跳过后可再次下载");
        workspace.Data.SkipDownloaded = true;
        saved.PublishedWriteUtc = DateTime.UnixEpoch;
        Check((await CheckGuides()).Ready.Count == 1, "时间戳变化不可沿用");
        saved.PublishedWriteUtc = null;
        Check((await CheckGuides()).Ready.Count == 1, "时间戳缺失不能仅凭长度跳过成品");
        File.AppendAllText(existing.Path, "!");
        saved.PublishedWriteUtc = File.GetLastWriteTimeUtc(existing.Path);
        Check((await CheckGuides()).Ready.Count == 1, "历史长度不符不可沿用");
        File.Delete(existing.Path);
        Check((await CheckGuides()).Ready.Count == 1, "删除成品后可以重新下载");
        workspace.Data.Jobs.Remove(bundle);

        var historySelection = Session(Item("guide", pdf));
        var historyOutput = (await Preflight.Check(historySelection, dir, registry, workspace, default)).Ready.Single().Output;
        Directory.CreateDirectory(Path.GetDirectoryName(historyOutput.Path)!);
        File.WriteAllText(historyOutput.Path, "test");
        var archive = new Job
        {
            Directory = dir, Site = "library", Source = "guides", Title = "指南", Finished = DateTime.Now,
            Files = [new Entry(historyOutput) { State = Status.Completed, Length = 4,
                PublishedWriteUtc = File.GetLastWriteTimeUtc(historyOutput.Path) }]
        };
        workspace.Data.Jobs.Add(archive);
        var matched = await Preflight.Check(historySelection, dir, registry, workspace, default);
        Check(matched.Downloaded == 1 && commits.RemoveHistory([archive.Id]) == QueueResult.Applied &&
            commits.CommitSelection(historySelection, matched, dir) == QueueResult.Stale,
            "移除唯一命中历史后原跳过清单失效");
        var rechecked = await Preflight.Check(historySelection, dir, registry, workspace, default);
        Check(rechecked.Downloaded == 0 && rechecked.Renamed.Count == 1 &&
            rechecked.Ready.Single().Output.Path != historyOutput.Path && File.ReadAllText(historyOutput.Path) == "test",
            "移除历史后预检仍为已有同名成品另存");
        File.Delete(historyOutput.Path);
    }
    // 第一页成功，第二页才发现独立授权方。换号后旧游标、旧页必须同时失效。
    var account = 1;
    var starts = 0;
    var portal = new Node("portal", "校园资料")
    {
        LoaderSite = "docs", RefreshOnIdentityChange = true,
        LoadPage = _ =>
        {
            starts++;
            return Task.FromResult(new ChildPage([Item("front", pdf with { Key = $"front-{account}" })],
                _ => account == 1 ? throw new LoginRequired("请授权", "campus")
                    : Task.FromResult(new ChildPage([Item("end", pdf with { Key = $"end-{account}" })]))));
        },
    };
    var access = Session(portal);
    try { await access.ResolveSelected(default); } catch (LoginRequired) { }
    var challenge = await Inspect(access);
    Check(challenge.LoginSites.SetEquals(["campus"]) && challenge.Ready.Count == 0, "分页失败保留独立授权目标");
    account++;
    await access.RefreshIdentity("campus", default);
    await access.ResolveSelected(default);
    Check(starts == 2 && (await Inspect(access)).Ready.Select(x => x.Output.File.Key)
        .SequenceEqual(["front-2", "end-2"]), "分页中途授权后从首页重建，禁止混合账号");
    account++;
    await access.RefreshIdentity("campus", default);
    Check(starts == 3 && access.Plan(dir).All(x => x.Output.File.Key.EndsWith("-3")),
        "成功重载后仍记住运行中发现的授权依赖");

    // 静态说明与动态首页并存。账号切换后只替换加载器发布的文件，旧游标不可再用。
    var cover = Item("guide", pdf with { Key = "guide" });
    var identity = "guest";
    var usedStaleCursor = false;
    var catalogRoot = new Node("books", "图书")
    {
        Children = { cover }, IdentitySites = ["campus"],
        LoadPage = _ =>
        {
            var reader = identity;
            return Task.FromResult(new ChildPage([Item("index", pdf with { Key = reader })], _ =>
            {
                usedStaleCursor |= reader != identity;
                return Task.FromResult(new ChildPage([Item("last", pdf with { Key = reader + "-last" })]));
            }));
        },
    };
    await catalogRoot.Expand(default);
    var librarySession = Session(catalogRoot);
    identity = "student";
    await librarySession.RefreshIdentity("campus", default);
    await librarySession.ResolveSelected(default);
    Check(catalogRoot.Children[0] == cover && !usedStaleCursor && (await Inspect(librarySession)).Ready
        .Select(row => row.Output.File.Key).SequenceEqual(["guide", "student", "student-last"]),
        "预载目录换号时保留静态说明，动态首页和游标均从新身份重建");

    var fallbackCalls = 0;
    var fallback = new Node("entry", "入口目录")
    {
        LoadPage = _ => Task.FromResult(new ChildPage([Item("entry-file", pdf with { Key = (++fallbackCalls).ToString() })],
            fallbackCalls == 1 ? _ => throw new LoginRequired("入口登录") : null)),
    };
    var fallbackSelection = Session(fallback);
    try { await fallbackSelection.ResolveSelected(default); } catch (LoginRequired) { }
    await fallbackSelection.RefreshIdentity("library", default);
    Check(fallbackCalls == 2 && fallbackSelection.Plan(dir).Single().Output.File.Key == "2",
        "未声明授权方时跟随入口登录重建分页");

    foreach (var self in new[] { false, true })
    {
        var loads = 0;
        var owner = new Node("owner", "附录")
        {
            File = self ? pdf : null, RefreshOnIdentityChange = true,
            LoadPage = _ => Task.FromResult(new ChildPage([Item("notes", pdf with { Key = (++loads).ToString() })])),
        };
        if (!self) owner.Children.Add(Item("paper", pdf));
        var session = Session(owner);
        await session.ResolveSelected(default);
        await session.RefreshIdentity("docs", default);
        Check(loads == 1, "正文处理方变化不刷新未声明该依赖的目录");
        await session.RefreshIdentity("library", default);
        Check(loads == 2, "默认目录身份始终跟随入口，与正文位置无关");
    }

    var laterCalls = 0;
    var rangeRoot = new Node("range", "课程")
    {
        Children = { Item("known", pdf) },
        LoadPage = _ => { laterCalls++; return Task.FromResult(new ChildPage([Item("later", pdf with { Key = "later" })])); },
    };
    var ranges = new Selection(new("library", "课程", "sample", null, rangeRoot, null,
        ["known", "later", "later"], [new("指定课程", "known", "later")], []));
    await ranges.ResolveSelected(default);
    var incompleteRange = await Inspect(ranges);
    Check(incompleteRange.Ready.Count == 1 && incompleteRange.Problems.Single().Contains("1 个目标尚未定位")
        && laterCalls == 0, "初始范围缺少目标时要求确认，不盲目翻页");
    ranges.Select("later");
    Check((await Inspect(ranges)) is { Problems.Count: 1, Ready.Count: 0 }, "只有未定位目标时也提示");
    ranges.Select("known");
    Check((await Inspect(ranges)).Problems.Count == 0, "重选清除未定位范围");
    ranges.Select(ranges.Catalog.Scopes.Single().Targets);
    await ranges.Expand(rangeRoot, default);
    Check((await Inspect(ranges)) is { Problems.Count: 0, Ready.Count: 2 } && laterCalls == 1,
        "手动定位后恢复完整快捷范围");

    var declaredCalls = 0;
    var shared = new Node("shared", "跨校目录")
    {
        LoaderSite = "docs", IdentitySites = ["campus", "partner"],
        LoadPage = _ => { declaredCalls++; return Task.FromResult(new ChildPage([Item("paper", pdf)])); },
    };
    var directorySession = Session(shared);
    await directorySession.ResolveSelected(default);
    await directorySession.RefreshIdentity("docs", default);
    Check(declaredCalls == 1, "身份依赖独立于目录处理方");
    await directorySession.RefreshIdentity("partner", default);
    await directorySession.RefreshIdentity("campus", default);
    Check(declaredCalls == 3, "目录支持多个显式授权依赖");

    foreach (var order in new[] { new[] { docs, tapes }, new[] { tapes, docs } })
    {
        var resolver = new InputResolver(new Sites(order, []));
        var entries = resolver.Prepare("分享 docs tapes\n分享 tapes");
        Check(entries.Length == 2 && entries.Select(r => r.Source.Site).ToHashSet().SetEquals(["docs", "tapes"])
            && entries.All(r => r.Source.Input == "12345"), "分享提取按站点和局部编号去重");
        var tapeRequest = resolver.Prepare("分享 tapes").Single();
        Check(await resolver.Resolve(tapeRequest, default) is ResolvedInput { Catalog.Site: "tapes" },
            "同一裸编号由提取方解析，不受注册顺序影响");
    }
    var router = new InputResolver(sites);
    var retry = router.Prepare("12345", "tapes", tracks).Single();
    foreach (var error in new Exception[] { new IOException("断网"), new LoginRequired("机构授权", "docs"),
        new LoginRequired("站点授权") })
    {
        tapes.ResolveError = error;
        var failure = (InputFailure)await router.Resolve(retry, default);
        Check(failure.LoginSite == (error is LoginRequired login ? login.Site ?? "tapes" : null)
            && failure.Reason == error.Message, "重试更新本次错误及授权目标");
        retry = failure.Request;
    }
    tapes.ResolveError = null;
    var resolvedAgain = (ResolvedInput)await router.Resolve(retry, default);
    Check(resolvedAgain.Catalog.Site == "tapes" && resolvedAgain.Request.History!.Single(o => o.File.Key == audio.Key)
        .Options == exact, "多轮失败后仍由原入口站点恢复历史单文件音轨");

    var bookProfile = new MediaProfile([new(MediaMode.Audio, CanEmbedChapters: true), new(MediaMode.Video)]);
    var book = audio with { Profile = new("book", Media: bookProfile) };
    var bookSettings = new Settings();
    var books = Session(Item("book", book), bookSettings);
    books.SetBatch(book, new(Media: new(MediaMode.Audio, QualityLimit: 720, Container: "MKV",
        AudioTrack: "private", EmbedChapters: true)));
    var savedBook = books.Plan(dir).Single().Output;
    books.Remember([books.Catalog.Root]);
    Check(savedBook.Options.Media == new MediaOptions(MediaMode.Audio, EmbedChapters: true)
        && bookSettings.ProfilePreferences.Values.Single() == savedBook.Options
        && !bookProfile.ChangeMode(savedBook.Options.Media!, MediaMode.Video).EmbedChapters,
        "有声书按模式声明章节，偏好排除文件音轨和无关视频参数");
    var bookSite = new Sites([new Provider("tapes")], []);
    workspace.Data.Jobs.Add(new Job { Title = "有声书", Site = "library", Source = "book", Directory = dir, Files = [new(savedBook)] });
    Check((await Preflight.Check(books, dir, bookSite, workspace, default)).Ready.Count == 0
        && (await Preflight.Check(Session(Item("book", book)), dir, bookSite, workspace, default)).Ready.Count == 1,
        "支持章节的音频将章节选项计入任务判重");
    workspace.Data.Jobs.Clear();
    var tableNow = Item("export", data with { Profile = null });
    var changedTable = Session(tableNow);
    changedTable.Restore([new(data.Reference, "export.json", new(Format: "json"))]);
    var lostFormat = await Inspect(changedTable);
    Check(lostFormat.Ready.Count == 0 && lostFormat.Changes.Single().Requested.Format == "json"
        && lostFormat.Problems.Single().Contains("export.csv"), "历史 JSON 变为固定 CSV 必须重新确认");
    changedTable.Override(tableNow, lostFormat.Changes.Single().Proposed);
    Check((await Inspect(changedTable)).Ready.Single().Output.Path.EndsWith("export.csv"),
        "明确接受当前规格后再次预检才放行");
    var simpleBook = Item("book", book with { Profile = new("simple", Media: new([new(MediaMode.Audio)])) });
    var lost = Session(simpleBook);
    lost.Restore([savedBook]);
    var lostChapters = await Preflight.Check(lost, dir, bookSite, workspace, default);
    Check(lostChapters.Ready.Count == 0 && lostChapters.Changes.Single().Requested.Media!.EmbedChapters
        && !lostChapters.Changes.Single().Proposed.Media!.EmbedChapters, "历史章节能力消失不能静默降级");

    var fixedReport = Item("memo", pdf);
    var memo = Session(fixedReport);
    memo.Restore([new(pdf.Reference, "past/memo.csv", new())]);
    var extensionChange = await Inspect(memo);
    Check(extensionChange.Ready.Count == 0 && extensionChange.Changes.Count == 1,
        "固定 CSV 变 PDF 需确认，即使两次都是空选项");
    memo.Override(fixedReport, extensionChange.Changes.Single().Proposed);
    Check((await Inspect(memo)).Ready.Count == 1, "接受新固定后缀后重新核对");
    var renamedMemo = Session(fixedReport);
    renamedMemo.Restore([new(pdf.Reference, "archive/old.PDF", new())]);
    Check((await Inspect(renamedMemo)).Ready.Count == 1, "改名、移动和后缀大小写不改变固定格式");

    // 同一文件的两版导出定义可以复用标识。相同后缀也不能证明成品含义相同。
    Node Export(string group, string suffix, string label = "标准") => Item("report", data with
    {
        Previewable = true, Profile = new(group, Formats: [new("standard", label, suffix)]),
    });
    var originalExport = Session(Export("v1", "csv")).Plan(dir).Single().Output;
    var exportHistory = System.Text.Json.JsonSerializer.Deserialize<Output>(
        System.Text.Json.JsonSerializer.Serialize(originalExport))!;
    Check(exportHistory.OptionScope != null && exportHistory == originalExport,
        "文档格式作用域随任务往返，保留局部格式标识");
    var renamedExport = Session(Export("v1", "CSV", "改名"));
    renamedExport.Restore([exportHistory]);
    Check((await Inspect(renamedExport)).Ready.Count == 1, "同组格式仅改文案和后缀大小写可恢复");
    foreach (var (group, suffix, oldScope) in new[] {
        ("v2", "pdf", true), ("v2", "csv", true), ("v1", "csv", false), ("v1", "pdf", true) })
    {
        var revised = Session(Export(group, suffix));
        revised.Restore([exportHistory with { OptionScope = oldScope ? exportHistory.OptionScope : null }]);
        var changes = await Inspect(revised);
        Check(changes.Ready.Count == 0 && changes.Changes.Single() is { PreviousExtension: ".csv" } change
            && change.CurrentExtension == "." + suffix && (await Inspect(revised)).Changes.Count == 1,
            $"格式需确认 {group} / {suffix} / 有作用域={oldScope}");
        revised.Override(revised.Catalog.Root, changes.Changes.Single().Proposed);
        Check((await Inspect(revised)).Ready.Count == 1, "接受新组后再核对，不重复提示");
    }
    var definition = "v1";
    var exports = new Node("exports", "个人导出")
    {
        IdentitySites = ["campus"],
        LoadPage = _ => Task.FromResult(new ChildPage([Export(definition, "csv")])),
    };
    var individual = Session(exports);
    await individual.ResolveSelected(default);
    var oldReport = exports.Children.Single();
    individual.Override(oldReport, originalExport.Options);
    Check(await individual.ResolvePreview(oldReport.Id, oldReport.File!, originalExport.Options, default) == oldReport,
        "原配置组允许预览单文件覆盖");
    definition = "v2";
    await individual.RefreshIdentity("campus", default);
    Check((await Inspect(individual)).Changes.Count == 1, "换号时单文件覆盖也须核对配置组");
    Check(await individual.ResolvePreview(oldReport.Id, oldReport.File!, originalExport.Options, default) == null,
        "跨组同标识不能自动重放登录前的预览");
    var fresh = Session(exports);
    Check(!fresh.HasOverride(exports.Children.Single()) && (await Inspect(fresh)).Ready.Count == 1,
        "同一目录的新会话不继承上一会话的单文件意图");
    individual.Override(exports.Children.Single(), null);
    individual.MarkSubmitted(exports.Children.Single());
    Check(!individual.Plan(dir).Any() && fresh.Plan(dir).Count == 1, "提交状态和输出计划仅在当前选择会话生效");
    workspace.Data.Jobs.Add(new Job { Title = "导出", Site = "library", Source = "exports", Directory = dir, Files = [new(exportHistory)] });
    Check((await Inspect(Session(Export("v2", "csv")))) is { Ready.Count: 1, Renamed.Count: 1 }
        && (await Inspect(Session(Export("v1", "csv")))).Ready.Count == 0, "同名同格式跨组走路径冲突，同组判重");
    workspace.Data.Jobs.Clear();
    Check(Session(a, new Settings { DefaultOptions = new(Format: "json") }).For(a).Format == "csv",
        "全局偏好不复制局部文档格式");

    var lazyRequests = 0;
    var lazy = new Node("lazy", "后续选项")
    {
        LoadOnlyOnDemand = true,
        LoadPage = _ => { lazyRequests++; return Task.FromResult(new ChildPage([Item("leaf", pdf)])); },
    };
    var course = new Node("course", "分支课程");
    course.Children.AddRange([Item("intro", pdf), lazy]);
    var explore = Session(course);
    await explore.ResolveSelected(default);
    Check((await Inspect(explore)).Ready.Single().Node.Id == "intro" && lazyRequests == 0,
        "继承选中只提交已探索内容，不要求按需分支发请求");
    explore.Select(lazy.Id);
    Check((await Inspect(explore)).Ready.Count == 0, "直接选中分支必须先补全");
    await explore.ResolveSelected(default);
    Check((await Inspect(explore)).Ready.Single().Node.Id == "leaf" && lazyRequests == 1, "直接选中补齐当前分支");

    var fixedVideo = new Resource("docs", "fixed", "视频", "mp4", "", "", "movie")
    {
        Profile = new("fixed-video", Media: new([new(MediaMode.VideoAndAudio)])),
    };
    var qualitySettings = new Settings { DefaultOptions = new(Media: new(QualityLimit: 1080, Codec: "AVC")) };
    var qualitySession = Session(Item("lecture", fixedVideo), qualitySettings);
    Check(qualitySession.Batch(fixedVideo).Media is { QualityLimit: 0, Codec: "AVC" },
        "全局偏好不传播来源自定义画质上限");
    qualitySession.SetBatch(fixedVideo, new(Media: new(QualityLimit: 3)));
    qualitySession.Remember([qualitySession.Catalog.Root]);
    var remapped = fixedVideo with { Site = "tapes" };
    Check(Session(Item("lecture", fixedVideo), qualitySettings).Batch(fixedVideo).Media!.QualityLimit == 3
        && Session(Item("lecture", remapped), qualitySettings).Batch(remapped).Media!.QualityLimit == 0,
        "按站点和配置组记忆画质档位，不传播给另一站点");

    var sized = qualitySession.Plan(dir).Single().Output;
    var bandwidth = fixedVideo with { Profile = fixedVideo.Profile! with { Id = "bandwidth" } };
    var switched = Session(Item("lecture", bandwidth));
    switched.Restore([System.Text.Json.JsonSerializer.Deserialize<Output>(
        System.Text.Json.JsonSerializer.Serialize(sized))!]);
    var changedQuality = await Inspect(switched);
    Check(changedQuality.Ready.Count == 0 && changedQuality.Changes.Single().Requested.Media!.QualityLimit == 3
        && changedQuality.Changes.Single().Proposed.Media!.QualityLimit == 0,
        "同一资源的画质档位跨配置组不能复用数值");
    var unchanged = Session(Item("lecture", fixedVideo));
    unchanged.Restore([sized]);
    Check((await Inspect(unchanged)).Ready.Single().Output.Options.Media!.QualityLimit == 3,
        "相同配置组的历史档位可直接复用");

    var unscoped = Session(Item("lecture", fixedVideo));
    unscoped.Restore([sized with { OptionScope = null }]);
    Check((await Inspect(unscoped)).Changes.Count == 1, "历史缺少画质作用域时要求确认");
    var sameLimit = Session(Item("lecture", bandwidth));
    sameLimit.SetBatch(bandwidth, sized.Options);
    workspace.Data.Jobs.Add(new Job { Title = "档位", Site = "library", Source = "video", Directory = dir, Files = [new(sized)] });
    Check((await Inspect(sameLimit)) is { Ready.Count: 1, Renamed.Count: 1 }
        && (await Inspect(unchanged)).Ready.Count == 0, "同数值不同画质组按路径冲突处理，同组才判重");
    workspace.Data.Jobs.Clear();

    var radio = audio with { Site = "docs", Profile = new("radio", Media: new([
        new(MediaMode.Audio, Containers: [new("m4a", "M4A", "m4a"), new("mka", "Matroska", "mka")])
    ])) };
    var radioNode = Item("radio", radio);
    var radioSettings = new Settings();
    var stream = Session(radioNode, radioSettings);
    stream.SetBatch(radio, new(Media: new(MediaMode.Audio, Audio: "AAC", Container: "mka")));
    var matroska = (await Inspect(stream)).Ready.Single().Output;
    stream.Remember([radioNode]);
    stream.Override(radioNode, new(Media: new(MediaMode.Audio, Audio: "AAC", Container: "m4a")));
    var mpeg = (await Inspect(stream)).Ready.Single().Output;
    Check(matroska.Path.EndsWith(".mka") && mpeg.Path.EndsWith(".m4a") && matroska.Options != mpeg.Options
        && Session(radioNode, radioSettings).For(radioNode) == matroska.Options, "同一 AAC 编码独立选择容器，保留批量偏好和单文件规格");
    workspace.Data.Jobs.Add(new Job { Title = "广播", Site = "library", Source = "radio", Directory = dir,
        Files = [new(matroska with { Path = mpeg.Path })] });
    Check((await Inspect(stream)) is { Ready.Count: 1, Renamed.Count: 1 },
        "同路径不同音频容器进入冲突处理，不合并为重复任务");
    workspace.Data.Jobs.Clear();
    var newRadio = Session(Item("radio", radio with { Profile = radio.Profile! with { Id = "radio2" } }));
    newRadio.Restore([matroska]);
    var radioChange = (await Inspect(newRadio)).Changes.Single();
    Check(matroska.OptionScope != null && radioChange.Proposed.Media is { Container: "m4a", Audio: "AAC" }
        && Session(radioNode, new Settings { DefaultOptions = matroska.Options }).For(radioNode) == mpeg.Options,
        "容器跨组或来自全局时提议当前默认容器，保留通用编码");
    var fixedNode = Item("fixed", fixedVideo);
    var withPreference = Session(fixedNode, new Settings
        { DefaultOptions = new(Media: new(Container: "MKV", EmbedChapters: true)) });
    var fixedOutput = (await Inspect(withPreference)).Ready.Single().Output;
    Check(fixedOutput.Path.EndsWith(".mp4") && fixedOutput.Options.Media is { Container: "", EmbedChapters: false }
        && fixedOutput.Options == Session(fixedNode).For(fixedNode), "固定容器忽略无关的全局 MKV 和章节偏好");
    var existingVideo = new Job { Title = "固定格式", Site = "library", Source = "fixed", Directory = dir, Files = [new(fixedOutput)] };
    workspace.Data.Jobs.Add(existingVideo);
    Check((await Inspect(Session(fixedNode))).Problems.Single().Contains("已在队列"),
        "未声明的容器偏好不影响队列判重");
    workspace.Data.Jobs.Remove(existingVideo);

    // 外层换号重建，内层可选加载器也必须遵守当前类型开关。
    var noteCalls = 0;
    var locked = false;
    var notes = new Node("school", "课程")
    {
        LoaderSite = "docs", RefreshOnIdentityChange = true,
        LoadPage = _ => Task.FromResult(new ChildPage([
            Item("public", pdf),
            new Node("notes", "私人笔记")
            {
                LoaderSite = "campus", OptionalTypes = [new(captions.Kind, "笔记")],
                LoadPage = _ =>
                {
                    noteCalls++;
                    if (locked) throw new LoginRequired("需校内授权");
                    return Task.FromResult(new ChildPage([Item("personal", captions), Item("other", captions with { Key = "other" })]));
                },
            },
        ])),
    };
    var school = Session(notes);
    await school.ResolveSelected(default);
    school.Toggle(notes.Children[1], false);
    school.Toggle(notes.Children[1].Children[0], true, self: true);
    school.Enable(captions.Kind, false);
    locked = true;
    await school.RefreshIdentity("docs", default);
    var publicOnly = await Inspect(school);
    Check(noteCalls == 1 && publicOnly.Problems.Count == 0 && publicOnly.LoginSites.Count == 0
        && publicOnly.Ready.Single().Node.Id == "public", "换号不请求已关闭的嵌套私人笔记，公开讲义可提交");
    locked = false;
    school.Enable(captions.Kind, true);
    await school.ResolveSelected(default);
    Check(noteCalls == 2 && !school.MissingSelections.Any()
        && (await Inspect(school)).Ready.Select(p => p.Node.Id).SequenceEqual(["public", "personal"]),
        "重新启用后即使父目录未选也能按原引用恢复单份笔记");

    var refresh = 0;
    var reloadable = new Node("translations", "翻译")
    {
        RefreshOnIdentityChange = true,
        OptionalTypes = [new(captions.Kind, "字幕")],
        LoadPage = _ => ++refresh == 2 ? throw new IOException("测试刷新失败")
            : Task.FromResult(new ChildPage([Item("lang", captions)])),
    };
    var refreshSelection = Session(reloadable);
    await reloadable.Expand(default);
    try { await refreshSelection.RefreshIdentity("library", default); }
    catch (IOException) { }
    Check(reloadable.State == LoadState.Failed && (await Inspect(refreshSelection)).Ready.Count == 0,
        "身份变化后附件刷新失败，不提交旧结果");
    await refreshSelection.ResolveSelected(default);
    Check(reloadable.Children.Count == 1 && (await Inspect(refreshSelection)).Ready.Count == 1,
        "附件原地重试不重复");
    refreshSelection.Enable(captions.Kind, false);
    reloadable.InvalidateFiles();
    await refreshSelection.ResolveSelected(default);
    Check(refresh == 3 && reloadable.HasMore, "关闭时不查询旧身份附件");
    refreshSelection.Enable(captions.Kind, true);
    await refreshSelection.ResolveSelected(default);
    Check(refresh == 4 && !reloadable.HasMore, "重新启用后核对当前身份附件");
    refreshSelection.Select();
    refreshSelection.Toggle(reloadable.Children.Single(), true, self: true);
    reloadable.InvalidateFiles();
    Check((await Inspect(refreshSelection)).Ready.Count == 0, "单选附件也必须复查旧身份结果");
    await refreshSelection.ResolveSelected(default);
    Check(refresh == 5 && (await Inspect(refreshSelection)).Ready.Single().Node.Id == "lang",
        "父目录未选也会刷新附件并恢复勾选");

    // 只单选原第一页的讲义，换号后排序改变。公开文件始终可以独立提交。
    var shifted = false;
    var pageFailure = false;
    var absent = false;
    var lastPageCalls = 0;
    Task<ChildPage> LastPage(CancellationToken ct)
    {
        lastPageCalls++;
        return Task.FromResult(new ChildPage([]));
    }
    Task<ChildPage> MovedPage(CancellationToken ct) => pageFailure ? throw new IOException("第二页失败")
        : Task.FromResult(new ChildPage(absent ? [] : [Item("chosen", pdf, "讲义 A")], LastPage));
    var folder = new Node("moves", "动态目录")
    {
        LoaderSite = "docs", RefreshOnIdentityChange = true,
        LoadPage = _ => Task.FromResult(shifted
            ? new ChildPage([Item("new", data)], MovedPage)
            : new ChildPage([Item("chosen", pdf, "讲义 A")], LastPage)),
    };
    var movingRoot = new Node("mixed", "资料");
    var open = Item("open", data);
    movingRoot.Children.AddRange([folder, open]);
    var moved = Session(movingRoot);
    moved.Select();
    await moved.Expand(folder, default);
    moved.Toggle(folder.Children.Single(), true, self: true);
    moved.Toggle(open, true, self: true);
    shifted = pageFailure = true;
    try { await moved.RefreshIdentity("docs", default); }
    catch (IOException) { }
    Check(folder.State == LoadState.Failed && folder.Children.Single().Id == "chosen"
        && (await Inspect(moved)).Ready.Single().Node == open, "跨页刷新失败保留旧行并隔离旧结果");
    pageFailure = false;
    await moved.ResolveSelected(default);
    Check((await Inspect(moved)).Ready.Select(p => p.Node.Id).SequenceEqual(["chosen", "open"])
        && lastPageCalls == 0 && !moved.HasPendingResolution(), "换号找回移到下一页的单选文件，找到后停止");
    absent = true;
    await moved.RefreshIdentity("docs", default);
    var missing = await Inspect(moved);
    Check(lastPageCalls == 1 && missing.Ready.Single().Node == open && missing.Problems.Single().Contains("讲义 A"),
        "末页仍未找回时列明缺失文件，公开项可单独提交");
    absent = false;
    await moved.RefreshIdentity("docs", default);
    Check(!moved.MissingSelections.Any() && (await Inspect(moved)).Ready.Count == 2,
        "再次换号后找回消失的单选文件");
    moved.Select();
    await moved.RefreshIdentity("docs", default);
    Check(!moved.HasPendingResolution() && !moved.MissingSelections.Any(), "清空范围后不追查旧选择");

    var previewResource = pdf with { Previewable = true };
    var previewRoot = new Node("preview-root", "未选中的预览目录")
    {
        LoaderSite = "tapes", RefreshOnIdentityChange = true,
        LoadPage = _ => Task.FromResult(new ChildPage([Item("preview", previewResource)])),
    };
    var previewSession = Session(previewRoot);
    previewSession.Select();
    await previewSession.Expand(previewRoot, default);
    var original = previewRoot.Children.Single();
    await previewSession.RefreshIdentity("tapes", default, original.Id);
    var currentPreview = await previewSession.ResolvePreview(original.Id, previewResource, new(), default);
    Check(currentPreview != null && currentPreview != original && previewSession.Plan(dir).Count == 0,
        "预览恢复时刷新未选中的文件，不改变选择");
    previewResource = previewResource with { Key = "replaced" };
    await previewSession.RefreshIdentity("tapes", default, original.Id);
    Check(await previewSession.ResolvePreview(original.Id, original.File!, new(), default) == null, "同节点换成另一份资源时不恢复旧预览");
    var stalePreview = previewRoot.Children.Single();
    await previewSession.RefreshIdentity("tapes", default);
    Check(previewRoot.Children.Single() == stalePreview, "未勾选时延迟刷新");
    var refreshed = await previewSession.ResolvePreview(original.Id, previewResource, new(), default);
    Check(refreshed != null && refreshed != stalePreview && previewSession.Plan(dir).Count == 0,
        "手动预览先刷新旧行，不把预览文件加入提交范围");

    var version = 0;
    var privateFolder = new Node("private", "私人目录")
    {
        LoaderSite = "docs", RefreshOnIdentityChange = true,
        LoadPage = _ => Task.FromResult(new ChildPage([Item("private-file", pdf with { Key = $"v{++version}" })])),
    };
    var privateSelection = Session(privateFolder);
    await privateSelection.ResolveSelected(default);
    await privateSelection.RefreshIdentity("tapes", default);
    Check(version == 1, "无关身份不刷新目录");
    await privateSelection.RefreshIdentity("docs", default);
    Check(privateSelection.Plan(dir).Single().Output.File.Key == "v2",
        "普通目录可单独声明身份依赖，无需可选附件类型");
    privateSelection.MarkSubmitted(privateFolder.Children.Single());
    await privateSelection.RefreshIdentity("docs", default);
    Check(privateSelection.Plan(dir).Single().Output.File.Key == "v3", "同位置的新资源不继承旧文件的已提交状态");

    // 父目录未选，子目录被明确选中但还没有加载出任何文件。
    var parentId = "A";
    var paths = new Node("departments", "院系")
    {
        RefreshOnIdentityChange = true, LoaderSite = "docs",
        LoadPage = _ => Task.FromResult(new ChildPage([new Node(parentId, "院系")
        {
            Children = { new Node("bundle", "资料包") { Children = { Item("memo", pdf with { Key = parentId }) } } },
        }])),
    };
    var chosen = Session(paths);
    await chosen.Expand(paths, default);
    chosen.Select("bundle");
    parentId = "B";
    await chosen.RefreshIdentity("docs", default);
    Check(chosen.MissingSelections.Single() == "资料包" && (await Inspect(chosen)).Ready.Count == 0,
        "整枝选择不跟随同标识目录移动到另一条路径");
    parentId = "A";
    await chosen.RefreshIdentity("docs", default);
    Check(!chosen.MissingSelections.Any() && chosen.Plan(dir).Single().Output.File.Key == "A",
        "原路径重新出现后恢复整枝选择");

    var visits = 0;
    var extra = 0;
    var accessible = true;
    var campus = new Node("classes", "选修")
    {
        RefreshOnIdentityChange = true, LoaderSite = "docs",
        LoadPage = _ => Task.FromResult(new ChildPage([
            Item("public", pdf), new Node("explored", "补充资料")
            {
                LoadOnlyOnDemand = true,
                LoadPage = _ =>
                {
                    visits++;
                    return Task.FromResult(new ChildPage(accessible ? [Item("handout", pdf with { Key = $"copy-{visits}" })] : [],
                        accessible ? _ => { extra++; return Task.FromResult(new ChildPage([])); } : null));
                },
            },
            new Node("untouched", "未探索") { LoadOnlyOnDemand = true,
                LoadPage = _ => { extra++; return Task.FromResult(new ChildPage([])); } },
        ])),
    };
    var learning = Session(campus);
    await learning.Expand(campus, default);
    await learning.Expand(campus.Children[1], default);
    await learning.RefreshIdentity("docs", default);
    await learning.ResolveSelected(default);
    Check(visits == 2 && extra == 0 && (await Inspect(learning)).Ready.Select(x => x.Output.File.Key)
        .SequenceEqual(["pdf", "copy-2"]), "换号恢复继承勾选的已探索页，不请求下一页或旁支");
    accessible = false;
    await learning.RefreshIdentity("docs", default);
    Check(learning.MissingSelections.Single() == "补充资料" && (await Inspect(learning)).Ready.Single().Node.Id == "public",
        "已探索内容消失需确认，公开文件仍能独立提交");

    var available = true;
    var own = new Node("own", "个人资料")
    {
        LoadOnlyOnDemand = true, RefreshOnIdentityChange = true,
        LoadPage = _ => Task.FromResult(new ChildPage(available ? [Item("paper", pdf)] : [])),
    };
    var selfRefresh = Session(new Node("catalog", "目录") { Children = { own } });
    await selfRefresh.Expand(own, default);
    available = false;
    await selfRefresh.RefreshIdentity("library", default);
    Check(selfRefresh.MissingSelections.Single() == "个人资料", "按需目录自身刷新为空也要提示");
    available = true;
    await selfRefresh.RefreshIdentity("library", default);
    Check(!selfRefresh.MissingSelections.Any() && selfRefresh.Plan(dir).Count == 1, "按需目录自身恢复后解除提示");

    // 正文既能单独选择，又承载已探索的按需附录。外层重建时两种意图不能互相覆盖。
    var bodyKey = "body";
    var appendixReads = 0;
    var beyondScope = 0;
    var hasAppendix = true;
    var manual = new Node("manual", "手册")
    {
        IdentitySites = ["campus"],
        LoadPage = _ => Task.FromResult(new ChildPage([new Node("article", "正文")
        {
            File = pdf with { Key = bodyKey }, LoadOnlyOnDemand = true,
            LoadPage = _ =>
            {
                appendixReads++;
                var group = new Node("group", "附录分组");
                if (hasAppendix)
                    group.Children.Add(Item("appendix", pdf with { Key = "appendix" }));
                return Task.FromResult(new ChildPage([group], _ =>
                {
                    beyondScope++;
                    return Task.FromResult(new ChildPage([]));
                }));
            },
        }])),
    };
    var manualSelection = Session(manual);
    await manualSelection.Expand(manual, default);
    var article = manual.Children.Single();
    await manualSelection.Expand(article, default);
    manualSelection.Toggle(article, false, self: true);
    manualSelection.Toggle(article, true, self: true);
    await manualSelection.RefreshIdentity("campus", default);
    await manualSelection.ResolveSelected(default);
    Check(appendixReads == 2 && beyondScope == 0 && (await Inspect(manualSelection)).Ready
        .Select(p => p.Node.Id).SequenceEqual(["article", "appendix"]), "单选正文仍恢复同一节点已探索的附录");
    bodyKey = "replacement";
    await manualSelection.RefreshIdentity("campus", default);
    Check(manualSelection.MissingSelections.Single() == "正文" && (await Inspect(manualSelection)).Ready.Single().Node.Id == "appendix",
        "正文换键仅阻塞原文件，已探索附录仍可提交");
    hasAppendix = false;
    await manualSelection.RefreshIdentity("campus", default);
    Check(manualSelection.MissingSelections.SequenceEqual(["正文"]) && (await Inspect(manualSelection)).Ready.Count == 0,
        "正文与目录同时缺失时同一位置只提示一次");
    bodyKey = "body";
    await manualSelection.RefreshIdentity("campus", default);
    await manualSelection.ResolveSelected(default);
    var emptyGroup = await Inspect(manualSelection);
    Check(manualSelection.MissingSelections.SequenceEqual(["正文"]) && emptyGroup.Problems.Count == 1
        && emptyGroup.Ready.Single().Node.Id == "article" && beyondScope == 0,
        "只剩空分组也提示附录缺失，不用正文或未探索的下一页填补");
    manualSelection.Toggle(manual.Children.Single(), false, self: true);
    Check(manualSelection.MissingSelections.Single() == "正文", "取消自身文件不清除目录范围的缺失提示");
    hasAppendix = true;
    await manualSelection.RefreshIdentity("campus", default);
    Check(!manualSelection.MissingSelections.Any() && (await Inspect(manualSelection)).Ready.Single().Node.Id == "appendix"
        && beyondScope == 0, "分组内重新出现有效文件后解除缺失，仍保留正文取消");

    // 明确选择整枝后再选自身文件，跨路径移动时仅自身文件能按原引用找回。
    var shelf = "original";
    var shelves = new Node("shelves", "书架")
    {
        IdentitySites = ["campus"],
        LoadPage = _ => Task.FromResult(new ChildPage([new Node(shelf, "分类")
        {
            Children = { new Node("volume", "卷") { File = pdf, Children = { Item("index", pdf with { Key = "index" }) } } },
        }])),
    };
    var volumes = Session(shelves);
    volumes.Select();
    await volumes.Expand(shelves, default);
    var volume = volumes.Nodes.Single(n => n.Id == "volume");
    volumes.Toggle(volume, true);
    volumes.Toggle(volume, true, self: true);
    shelf = "moved";
    await volumes.RefreshIdentity("campus", default);
    Check(volumes.MissingSelections.SequenceEqual(["卷"]) && (await Inspect(volumes)).Ready.Single().Node.Id == "volume",
        "自身文件按稳定引用找回，不掩盖同节点整枝原路径缺失");
    shelf = "original";
    await volumes.RefreshIdentity("campus", default);
    Check(!volumes.MissingSelections.Any() && (await Inspect(volumes)).Ready.Count == 2,
        "整枝回到原路径后与自身文件一起恢复");

    // 内层加载器的登录目标在手动展开、外层重建和预检中应一致。
    foreach (var (explicitSite, loaderSite, fileSite, expectedSite) in new (string?, string?, string?, string)[]
    {
        (null, null, null, "library"),
        (null, null, "docs", "library"),
        (null, "school", "docs", "school"),
        ("sso", "school", "docs", "sso"),
    })
    {
        var needsAuth = false;
        Node Inner() => new("inner", "校内资料")
        {
            LoaderSite = loaderSite, File = fileSite == null ? null : pdf with { Site = fileSite },
            LoadPage = _ => needsAuth ? throw new LoginRequired("校内授权", explicitSite)
                : Task.FromResult(new ChildPage([Item("private", pdf)])),
        };
        var storage = new Node("outer", "存储")
        {
            LoaderSite = "storage", IdentitySites = ["campus"],
            LoadPage = _ => Task.FromResult(new ChildPage([Inner()])),
        };
        var library = Session(storage);
        library.Select();
        await library.Expand(storage, default);
        await library.Expand(storage.Children.Single(), default);
        library.Toggle(library.Nodes.Single(n => n.Id == "private"), true, self: true);
        needsAuth = true;
        string? directSite = null, restoredSite = null;
        var direct = Session(Inner());
        try { await direct.Expand(direct.Catalog.Root, default); }
        catch (LoginRequired e) { directSite = e.Site; }
        try { await library.RefreshIdentity("campus", default); }
        catch (LoginRequired e) { restoredSite = e.Site; }
        var denied = await Inspect(library);
        Check(directSite == expectedSite && (await Inspect(direct)).LoginSites.SetEquals([expectedSite])
            && restoredSite == expectedSite && denied.LoginSites.SetEquals([expectedSite])
            && denied.Ready.Count == 0, $"内层授权目标保持为 {expectedSite}，外层不改写且不发布旧文件");
        needsAuth = false;
        await library.RefreshIdentity("storage", default);
        Check(storage.State == LoadState.Failed, "外层处理方不因内层登录失败获得额外的身份依赖");
        await library.RefreshIdentity(expectedSite, default);
        Check((await Inspect(library)).Ready.Single().Node.Id == "private",
            $"登录 {expectedSite} 后可恢复内层单选");
    }

    var chapterState = "present";
    var chapterLoads = 0;
    Node Chapter() => new("chapter", "未展开的课程")
    {
        LoadOnlyOnDemand = true,
        LoadPage = _ => { chapterLoads++; return Task.FromResult(new ChildPage([Item("notes", pdf)])); },
    };
    var lessons = new Node("courses", "课程")
    {
        RefreshOnIdentityChange = true, LoaderSite = "docs",
        LoadPage = _ => chapterState == "failed" ? throw new IOException("目录刷新失败")
            : Task.FromResult(new ChildPage(chapterState == "absent" ? [] : [Chapter()])),
    };
    var enrolled = Session(new Node("library", "资料库") { Children = { lessons, open } });
    enrolled.Select();
    await enrolled.Expand(lessons, default);
    enrolled.Toggle(lessons.Children.Single(), true);
    enrolled.Toggle(open, true, self: true);
    chapterState = "failed";
    try { await enrolled.RefreshIdentity("docs", default); } catch (IOException) { }
    var courseReport = await Inspect(enrolled);
    Check(courseReport.Problems.Count == 1 && courseReport.Ready.Single().Node == open && chapterLoads == 0,
        "未展开的显式分支换号失败时必须提示，公开文件独立可交");
    chapterState = "absent";
    await enrolled.ResolveSelected(default);
    Check(enrolled.MissingSelections.Single() == "未展开的课程" && (await Inspect(enrolled)).Problems.Count == 1,
        "换号后显式目录消失时保留缺失提示");
    chapterState = "present";
    await enrolled.RefreshIdentity("docs", default);
    await enrolled.ResolveSelected(default);
    Check(chapterLoads == 1 && !enrolled.MissingSelections.Any() && (await Inspect(enrolled)).Ready.Count == 2,
        "找回未展开的显式分支并补全，未选父目录不影响恢复");
    chapterState = "absent";
    await enrolled.RefreshIdentity("docs", default);
    enrolled.Toggle(lessons, false);
    chapterState = "present";
    await enrolled.RefreshIdentity("docs", default);
    await enrolled.Expand(lessons, default);
    Check(!enrolled.MissingSelections.Any() && !enrolled.HasPendingResolution() && enrolled.Plan(dir).Single().Node == open,
        "取消父分支后不恢复曾经缺失的子分支");

    Resource? currentFile = pdf;
    var reports = new Node("reports", "报告")
    {
        LoaderSite = "docs", RefreshOnIdentityChange = true,
        LoadPage = _ => Task.FromResult(new ChildPage([new Node("latest", "原报告") { File = currentFile }])),
    };
    var single = Session(reports);
    single.Select();
    await single.Expand(reports, default);
    single.Toggle(reports.Children.Single(), true, self: true);
    foreach (var replacement in new Resource?[] { pdf with { Key = "replacement" }, pdf with { Site = "tapes" }, null })
    {
        currentFile = replacement;
        await single.RefreshIdentity("docs", default);
        var changed = await Inspect(single);
        Check(single.MissingSelections.Single() == "原报告" && changed.Problems.Count == 1
            && changed.Ready.Count == 0 && !single.Plan(dir).Any(), "同位置换键、换站或改为占位均不能替代显式文件");
    }
    currentFile = pdf;
    await single.RefreshIdentity("docs", default);
    Check(!single.MissingSelections.Any() && single.Plan(dir).Single().Output.File == pdf.Reference, "原资源再次出现后恢复单选");
    currentFile = pdf with { Key = "replacement" };
    await single.RefreshIdentity("docs", default);
    single.Toggle(reports.Children.Single(), true, self: true);
    Check(!single.MissingSelections.Any() && single.Plan(dir).Single().Output.File == currentFile.Reference,
        "用户可明确接受替代文件");

    var inherited = Session(reports);
    inherited.Toggle(reports.Children.Single(), false, self: true);
    currentFile = pdf;
    await inherited.RefreshIdentity("docs", default);
    Check(inherited.Plan(dir).Single().Output.File == pdf.Reference,
        "整枝跟随新资源，取消旧文件的例外不误伤同位置替代项");
    currentFile = pdf with { Key = "replacement" };
    await inherited.RefreshIdentity("docs", default);
    Check(!inherited.Plan(dir).Any(), "原文件再次出现仍遵循单文件取消");

    var nestedVersion = 0;
    var unrelated = 0;
    var failLeaf = false;
    Task<ChildPage> LeafPage(CancellationToken token) => failLeaf ? throw new IOException("内页失败")
        : Task.FromResult(new ChildPage([Item("deep-pdf", previewResource with { Key = "stable" }, $"第{nestedVersion}版")]));
    var topicId = "topic";
    Node Topic() => new(topicId, "专题")
    {
        LoadOnlyOnDemand = true,
        LoadPage = token => Task.FromResult(new ChildPage([], LeafPage)),
    };
    var conference = new Node("conference", "会议")
    {
        RefreshOnIdentityChange = true, LoaderSite = "docs",
        LoadPage = token => Task.FromResult(new ChildPage([new Node("year", "年度")
        {
            Children = { Topic(), new Node("elsewhere", "未探索") { LoadPage = _ =>
                { unrelated++; return Task.FromResult(new ChildPage([])); } } },
        }])),
    };
    var deep = Session(conference);
    deep.Select();
    await deep.Expand(conference, default);
    var topic = deep.Nodes.Single(n => n.Id == "topic");
    await deep.Expand(topic, default);
    await deep.Expand(topic, default);
    var leaf = topic.Children.Single();
    deep.Toggle(leaf, true, self: true);
    nestedVersion++;
    failLeaf = true;
    try { await deep.RefreshIdentity("docs", default); } catch (IOException) { }
    Check(conference.State == LoadState.Failed && !(await Inspect(deep)).Ready.Any(), "内层加载失败不发布半棵新树");
    failLeaf = false;
    await deep.ResolveSelected(default);
    Check((await Inspect(deep)).Ready.Single().Node.Title == "第1版" && !deep.MissingSelections.Any()
        && unrelated == 0, "换号后沿稳定路径找回嵌套分页单选，不探索旁支");
    deep.Select();
    nestedVersion++;
    await deep.RefreshIdentity("docs", default, leaf.Id);
    Check((await deep.ResolvePreview(leaf.Id, leaf.File!, new(), default))?.Title == "第2版"
        && !deep.Plan(dir).Any() && unrelated == 0, "未选中的深层预览按路径恢复");
    deep.Toggle(deep.Nodes.Single(n => n.Id == leaf.Id), true, self: true);
    topicId = "relocated";
    await deep.RefreshIdentity("docs", default);
    Check(deep.MissingSelections.Count() == 1, "路径改变时不盲目探索所有新分支");
    var relocated = deep.Nodes.Single(n => n.Id == topicId);
    await deep.Expand(relocated, default);
    await deep.Expand(relocated, default);
    Check(!deep.MissingSelections.Any() && (await Inspect(deep)).Ready.Single().Node.Id == leaf.Id,
        "普通展开重新找到明确勾选的文件后清除缺失项");
    // 末级目录标识相同，但它现在位于不同父节点下。只有手动展开才能找回单文件。
    var movedFolder = false;
    var movedCalls = 0;
    Node PacketParent() => new(movedFolder ? "B" : "A", "资料区")
    {
        Children = { new Node("packet", "资料包")
        {
            LoadOnlyOnDemand = true,
            LoadPage = _ => { movedCalls++; return Task.FromResult(new ChildPage([Item("paper", pdf)])); },
        } },
    };
    var papers = new Node("papers", "论文")
    {
        IdentitySites = ["campus"],
        LoadPage = _ => Task.FromResult(new ChildPage([PacketParent()])),
    };
    var packet = Session(papers);
    packet.Select();
    await packet.Expand(papers, default);
    await packet.Expand(packet.Nodes.Single(n => n.Id == "packet"), default);
    packet.Toggle(packet.Nodes.Single(n => n.Id == "paper"), true, self: true);
    movedFolder = true;
    await packet.RefreshIdentity("campus", default);
    await packet.ResolveSelected(default);
    Check((await Inspect(packet)).Ready.Count == 0 && packet.MissingSelections.Count() == 1 && movedCalls == 1,
        "补全不跨父路径自动展开同标识按需目录");
    await packet.Expand(packet.Nodes.Single(n => n.Id == "packet"), default);
    Check((await Inspect(packet)).Ready.Count == 1 && !packet.MissingSelections.Any() && movedCalls == 2,
        "手动探索新路径后按稳定引用恢复单文件");

    var expired = false;
    var failedRefresh = new Node("private-docs", "账号目录")
    {
        LoaderSite = "docs", RefreshOnIdentityChange = true,
        LoadPage = _ => expired ? throw new IOException("刷新失败") : Task.FromResult(new ChildPage([Item("stale", pdf)])),
    };
    var publicRoot = new Node("open", "会议");
    var independent = new Node("public-docs", "独立目录")
    {
        LoaderSite = "docs", RefreshOnIdentityChange = true,
        LoadPage = _ => Task.FromResult(new ChildPage([Item("slides", pdf, expired ? "新版讲义" : "旧版讲义")])),
    };
    publicRoot.Children.AddRange([failedRefresh, independent]);
    var split = Session(publicRoot);
    await split.ResolveSelected(default);
    split.Select();
    split.Toggle(failedRefresh.Children.Single(), true, self: true);
    split.Toggle(independent.Children.Single(), true, self: true);
    expired = true;
    try { await split.RefreshIdentity("docs", default); }
    catch (IOException) { }
    var partial = await Inspect(split);
    Check(partial.Ready.Single().Node.Id == "slides" && partial.Ready.Single().Node.Title == "新版讲义"
        && partial.Problems.Count == 1,
        "单选旧附件刷新失败时只允许确认提交其余公开文件");

    var publicPages = new Node("public-pages", "公开材料")
    {
        LoadPage = _ => Task.FromResult(new ChildPage([], _ =>
            Task.FromResult(new ChildPage([Item("public-page", pdf with { Key = "public-page" })])))),
    };
    publicRoot.Children.Add(publicPages);
    split.Toggle(publicPages, true);
    try { await split.ResolveSelected(default); } catch (IOException) { }
    var independentResult = await Inspect(split);
    Check(independentResult.Ready.Select(e => e.Node.Id).SequenceEqual(["slides", "public-page"])
        && independentResult.Problems.Count == 1, "前序刷新失败仍补齐后续公开目录所有分页");
    split.MarkSubmitted(publicPages.Children.Single());
    expired = false;
    split.MarkSubmitted(independent.Children.Single());
    await split.ResolveSelected(default);
    Check((await Inspect(split)).Ready.Single().Node.Id == "stale", "刷新重试不重复提交独立目录");

    var protectedFolder = new Node("locked", "内部资料")
    {
        LoaderSite = "tapes", LoadPage = _ => throw new LoginRequired("验证身份"),
    };
    var freeFolder = new Node("public", "公开资料")
    {
        LoadPage = _ => Task.FromResult(new ChildPage([Item("public-note", pdf)])),
    };
    var separated = Session(new Node("separate", "跨站") { Children = { protectedFolder, freeFolder } });
    try { await separated.ResolveSelected(default); } catch (LoginRequired) { }
    var separateReport = await Inspect(separated);
    Check(separateReport.Ready.Single().Node.Id == "public-note" && separateReport.Problems.Count == 1
        && separateReport.LoginSites.SetEquals(["tapes"]),
        "首次加载受限时仍允许独立的公开分支提交");

    var late = new TaskCompletionSource<ChildPage>();
    var inFlight = new Node("waiting", "换号") { LoadPage = _ => late.Task, RefreshOnIdentityChange = true };
    var oldRequest = inFlight.Expand(default);
    inFlight.InvalidateFiles();
    late.SetResult(new([Item("expired", pdf)]));
    await oldRequest;
    Check(inFlight.Children.Count == 0 && inFlight.HasMore, "换号后忽略旧身份的在途首次加载");

    docs.LoginTarget = "tapes";
    Check((await sites.Inspect(data, new(), default)).LoginSite == "tapes"
        && (await Inspect(Session(a))).LoginSites.SetEquals(["tapes"]), "样本与预检保留实际授权站点");
    docs.LoginTarget = null;
    docs.Result = new(Access.Suggested, LoginSite: "tapes");
    Check((await sites.Inspect(data, new(), default)).LoginSite == "tapes"
        && (await Inspect(Session(a))).Ready.Count == 1, "跨站建议登录仍可跳过");
    docs.Result = new();
    var pre = await Inspect(s);
    Check(pre.Ready.Count == 3 && pre.LoginSites.SetEquals(["tapes"]), "跨站部分提交只阻塞录音");
    foreach (var entry in pre.Ready)
        s.MarkSubmitted(entry.Node);
    tapes.Result = new();
    Check((await Inspect(s)).Ready.Single().Node == c, "重新授权后仅剩受阻文件");
    var doc = Session(Item("one", pdf));
    docs.Result = new(Extension: "txt");
    Check((await Inspect(doc)).ChangedPaths.Count == 1 && doc.Plan(dir).Single().Output.Path.EndsWith(".txt")
        && (await Inspect(doc)).Ready.Count == 1, "后缀变化退回预览，重新确认后才能入队");
    docs.Result = new(Extension: "../bad");
    Check((await Inspect(doc)).Problems.Count == 1, "拒绝非法成品后缀");
    docs.Result = new();
    docs.Result = new(Bytes: 100);
    Check((await Inspect(Session(Item("direct", pdf)))).RequiredBytes == 100, "直存文件只计算一份成品空间");
    docs.Result = new(Bytes: 100, TemporaryBytes: 40);
    var budget = await Inspect(Session(root));
    Check(budget.KnownBytes == 300 && budget.TemporaryBytes == 120 && budget.RequiredBytes == 420,
        "按策略汇总额外暂存空间，成品大小独立显示");
    docs.Result = new();
    var dup = new Node("dups", "重复");
    dup.Children.AddRange([a, Item("second", data with { Type = "重命名" }, "a"),
        Item("third", data, "另存"), Item("fourth", data with { Key = "other" }, "a")]);
    var duplicates = Session(dup);
    var result = await Inspect(duplicates);
    Check(result.Ready.Count == 3 && result.Problems.Count == 1 && result.Renamed.Count == 1,
        "同批精确去重，异路径保留，异资源重名另存");
    var recording = plan.Single(p => p.Node == c).Output;
    workspace.Data.Jobs.Add(new Job
    {
        Title = "录音", Site = "library", Source = "sample", Directory = dir,
        Files = [new Entry(recording) { State = Status.Paused }],
    });
    workspace.Data.Jobs.Add(new Job
    {
        Title = "existing", Site = "library", Source = "sample", Directory = dir,
        Files = [new Entry(result.Ready[0].Output)],
    });
    workspace.Save();
    var roundTrip = new Workspace(new WorkspaceFile(local), new OutputStorage());
    Check(!File.ReadAllText(local.Location("workspace.json")).Contains("结构化数据")
        && roundTrip.Data.Jobs.Last().Files.Single().Output.Options.Format == "csv"
        && !File.ReadAllText(local.Location("workspace.json")).Contains("\"TypeId\""),
        "仅持久化输出意图，候选能力不写入任务");
    var paused = roundTrip.Data.Jobs.First().Files.Single();
    Check(paused.State == Status.Paused && paused.Output.Path == recording.Path
        && paused.Output.Options == recording.Options && paused.Output.File == audio.Reference,
        "暂停任务重启后保留路径、有效规格和稳定引用");
    var queued = roundTrip.Data.Jobs.Last().Files.Single();
    queued.State = Status.Login;
    queued.LoginSite = "tapes";
    roundTrip.Save();
    var afterLogin = new Workspace(new WorkspaceFile(local), new OutputStorage());
    var queue = new DownloadQueue(sites, afterLogin, new TemporaryCleanup(afterLogin, new TemporaryDirectory()));
    var pending = afterLogin.Data.Jobs.Last().Files.Single();
    queue.Authenticated("docs");
    Check(pending.State == Status.Login, "错误的身份不能解除登录阻塞");
    queue.Authenticated("tapes");
    Check(pending.State == Status.Waiting && afterLogin.Data.Jobs[0].Files[0].State == Status.Paused,
        "跨站登录目标持久化，恢复不改变手动暂停");
    var otherLabel = Session(Item("a", data with { Type = "换个名称" }));
    Check((await Preflight.Check(otherLabel, dir, sites, roundTrip, default)).Problems.Count == 1,
        "跨进程去重忽略显示名和候选能力");
    var again = Session(Item("c", audio));
    again.Restore([paused.Output]);
    Check(again.Plan(dir).Single().Output.Options == recording.Options
        && (await Preflight.Check(again, dir, sites, afterLogin, default)).Problems.Count == 1,
        "重启后按历史有效规格判重");
    otherLabel.SetBatch(data, new(Format: "unknown"));
    Check((await Inspect(otherLabel)).Ready.Count == 0, "明确规格失效不可静默替换");
    var largeConference = new Node("largeConference", "课程资料");
    var fetches = 0;
    for (var index = 0; index < 1000; index++)
    {
        var code = index.ToString();
        largeConference.Children.Add(new Node("lecture" + code, "报告" + code)
        {
            LoadPage = _ =>
            {
                fetches++;
                return Task.FromResult(new ChildPage([Item("paper" + code, pdf with { Key = code })]));
            },
        });
    }
    var allPapers = Session(largeConference);
    allPapers.Toggle(largeConference.Children[10], false);
    await allPapers.ResolveSelected(default);
    Check(fetches == 999 && allPapers.Plan(dir).Select(x => x.Output.File.Key)
        .SequenceEqual(Enumerable.Range(0, 1000).Except([10]).Select(n => n.ToString())),
        "批量补齐独立报告时保留排除项、原始顺序和文件引用");

    var delayedPage = new TaskCompletionSource<ChildPage>();
    var expandedAfterCancel = false;
    var schedules = new Node("schedules", "报告日程");
    schedules.Children.Add(new Node("first-day", "首日") { LoadPage = _ => delayedPage.Task });
    var secondDay = new Node("second-day", "次日")
    {
        LoadPage = _ =>
        {
            expandedAfterCancel = true;
            return Task.FromResult(new ChildPage([]));
        }
    };
    schedules.Children.Add(secondDay);
    var agenda = Session(schedules);
    var loadingAgenda = agenda.ResolveSelected(default);
    agenda.Toggle(secondDay, false);
    delayedPage.SetResult(new ChildPage([]));
    await loadingAgenda;
    Check(!expandedAfterCancel, "等待前一页时取消的分支不会被旧批次继续展开");

    var pool = new Bandwidth();
    pool.Configure(4, 0, 2);
    using (var session = pool.Begin())
    {
        using var page = await pool.Acquire("a", default, TransferPurpose.Metadata);
        Check(session.Phase == TransferPhase.Preparing, "元数据不计作文件下载");
        using var first = await pool.Acquire("a", default);
        using var second = await Task.Run(() => pool.Acquire("A", default));
        using var stop = new CancellationTokenSource();
        var queuedBlock = pool.Acquire("a", stop.Token);
        Check(session.Phase == TransferPhase.Downloading && !queuedBlock.IsCompleted, "同一文件部分分块等待时仍在传输");
        stop.Cancel();
        try { await queuedBlock; throw new Exception("未取消排队分块"); }
        catch (OperationCanceledException) { }
        second.Dispose();
        second.Dispose();
        Check(session.Phase == TransferPhase.Downloading, "重复释放分块不影响同文件其他连接");
        first.Dispose();
        Check(session.Phase == TransferPhase.Preparing, "取消和释放后清除文件连接状态");
    }
    using var hostA = await pool.Acquire("a", default);
    using var hostB = await pool.Acquire("a", default);
    using var cancelSlot = new CancellationTokenSource();
    var third = pool.Acquire("a", cancelSlot.Token);
    using var separate = await pool.Acquire("b", default);
    using var fourth = await pool.Acquire("b", default);
    var fifth = pool.Acquire("c", default);
    Check(!third.IsCompleted && !fifth.IsCompleted, "主机达到配额时其他来源仍可使用全局空位");
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Task<IDisposable> Metadata(string host) => pool.Acquire(host, deadline.Token, TransferPurpose.Metadata);
        using var page = await Metadata("a");
        var probe = Metadata("A");
        using var index = await Metadata("b");
        var thirdPage = Metadata("c");
        Check(!probe.IsCompleted && !thirdPage.IsCompleted && !third.IsCompleted && !fifth.IsCompleted,
            "四路下载和两路解析可共存，解析同主机限一，下载不能借用解析名额");
        index.Dispose();
        using var nextIndex = await thirdPage;
        Check(!probe.IsCompleted && !fifth.IsCompleted, "解析按主机补位，释放解析名额不会唤醒下载");
        deadline.Cancel();
        try { await probe; throw new Exception("解析排队取消失败"); }
        catch (OperationCanceledException) { }
        page.Dispose();
        using var retriedPage = await pool.Acquire("a", default, TransferPurpose.Metadata).WaitAsync(TimeSpan.FromSeconds(1));
        Check(!third.IsCompleted && !fifth.IsCompleted, "解析取消后可重试，下载配额仍独立");
    }
    cancelSlot.Cancel();
    try { await third; throw new Exception("排队取消失败"); }
    catch (OperationCanceledException) { }
    pool.Configure(5, 0, 2);
    using var added = await fifth.WaitAsync(TimeSpan.FromSeconds(1));
    pool.Configure(4, 0, 2);
    var waitingSlot = pool.Acquire("a", default);
    separate.Dispose();
    hostA.Dispose();
    using var nextLease = await waitingSlot.WaitAsync(TimeSpan.FromSeconds(1));
    Check(pool.MiB == 0, "取消、升档和降档均能释放配额，重复释放安全");

    {
        const string marker = "AUDIT_MARKER";
        const string detail = "https://example.invalid/?test=" + marker;
        foreach (var (error, state, hint) in new (Exception, Status, string)[]
        {
            (new InvalidOperationException(detail), Status.Failed, "下载失败"),
            (new LoginRequired(detail, "campus"), Status.Login, "登录"),
            (new RestartRequired(detail), Status.Restart, "从头下载"),
            (new HttpRequestException(detail), Status.Failed, "网络"),
            (new IOException(detail, OperatingSystem.IsWindows() ? 112 : 28), Status.Failed, "磁盘空间")
        })
        {
            var scratch = new LocalData(Path.Combine(dir, Guid.NewGuid().ToString("N")));
            var stateFile = scratch.Location("workspace.json");
            var ws = new Workspace(new WorkspaceFile(scratch), new OutputStorage());
            var site = new Provider("docs") { DownloadError = error };
            var failureQueue = new DownloadQueue(new Sites([site], []), ws, new TemporaryCleanup(ws, new TemporaryDirectory()));
            var entry = new Entry(new(pdf.Reference, scratch.Location("test.pdf"), new()));
            var job = new Job { Title = "样本", Site = "library", Source = "book", Directory = dir, Files = [entry] };
            ws.Data.Jobs.Add(job);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            failureQueue.Changed += () => { if (entry.State == state && failureQueue.Idle) stopped.TrySetResult(); };
            failureQueue.Pump();
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!File.ReadAllText(stateFile).Contains(marker), "队列失败落盘不含异常原文 " + error.GetType().Name);
            entry.Progress = new(detail, 8, 24, Recovery.Bytes);
            ws.Save();
            var restored = new Workspace(new WorkspaceFile(scratch), new OutputStorage()).Data.Jobs.Single().Files.Single();
            Check(!File.ReadAllText(stateFile).Contains(marker) && restored.State == state
                && restored.Error.Contains(hint) && restored.Progress is { Received: 8, Total: 24, Recovery: Recovery.Bytes }
                && (state != Status.Login || restored.RequiredSite == "campus"), "重启保留进度、授权和安全提示 " + hint);
            site.DownloadError = null;
            var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            failureQueue.Changed += () => { if (entry.State == Status.Completed && failureQueue.Idle) complete.TrySetResult(); };
            if (state == Status.Login) failureQueue.Authenticated("campus");
            else failureQueue.Resume(job, state, new HashSet<Guid> { entry.Id });
            failureQueue.Pump();
            await complete.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var archived = new Workspace(new WorkspaceFile(scratch), new OutputStorage()).Data.Jobs.Single();
            Check(archived.Finished != null && archived.Files.Single().Error == "" && !File.ReadAllText(stateFile).Contains(marker),
                "重试归档清除失败类别且不写原文 " + hint);
        }
    }
    var cleanupData = new LocalData(Path.Combine(dir, "cleanup"));
    var savedQueue = new Workspace(new WorkspaceFile(cleanupData), new OutputStorage());
    var chapter = new Entry(new(pdf.Reference, Path.Combine(dir, "chapter.pdf"), new())) { State = Status.Paused };
    var chapterJob = new Job { Title = "资料", Directory = dir, Site = "library", Source = "docs", Files = [chapter] };
    savedQueue.Data.Jobs.Add(chapterJob);
    var retained = new TemporaryOutput(chapter.Id, chapter.Output.Path);
    var stage = Directory.CreateDirectory(Path.Combine(dir, ".shiliu-" + chapter.Id.ToString("N"), "group"));
    var partialPath = Path.Combine(stage.FullName, "piece");
    File.WriteAllText(partialPath, "partial");
    File.WriteAllText(chapter.Output.Path, "unrelated");
    savedQueue.Data.PendingCleanup.Add(retained);
    var retireStorage = new TemporaryCleanup(savedQueue, new TemporaryDirectory());
    var retireQueue = new DownloadQueue(sites, savedQueue, retireStorage);
    Check(retireStorage.PendingCleanup.Length == 0, "设置页隐藏仍可恢复的暂存");
    await retireStorage.Cleanup([retained], delete: true);
    Check(File.Exists(partialPath), "即使登记错误也保留未完成任务的暂存");
    using (var lockedInput = File.Open(partialPath, FileMode.Open, FileAccess.Read, FileShare.None))
        await retireQueue.Skip(chapterJob, chapter);
    var retryCleanup = new TemporaryCleanup(new Workspace(new WorkspaceFile(cleanupData), new OutputStorage()), new TemporaryDirectory());
    if (OperatingSystem.IsWindows())
        Check(retryCleanup.PendingCleanup.Length == 1, "文件被占用时持久化待清理名单");
    if (OperatingSystem.IsWindows())
    {
        var preview = await retryCleanup.Cleanup(retryCleanup.PendingCleanup, delete: false);
        Check(preview.Bytes == 7 && File.Exists(partialPath), "查看暂存占用不删除内容");
    }
    await retryCleanup.Cleanup(retryCleanup.PendingCleanup, delete: true);
    Check(!File.Exists(partialPath) && File.ReadAllText(chapter.Output.Path) == "unrelated"
        && new Workspace(new WorkspaceFile(cleanupData), new OutputStorage()).Data.PendingCleanup.Count == 0, "重启后仅清理私有目录，保留目标文件");

    // 已完结状态尚未落盘时，即使手动提交清理也必须保留可恢复数据。
    var failedSave = new Workspace(new WorkspaceFile(cleanupData), new OutputStorage());
    var failedStorage = new TemporaryCleanup(failedSave, new TemporaryDirectory());
    var failedQueue = new DownloadQueue(sites, failedSave, failedStorage);
    var draft = new Entry(new(pdf.Reference, Path.Combine(dir, "draft.pdf"), new()));
    var draftJob = new Job { Title = "草稿", Directory = dir, Site = "library", Source = "docs", Files = [draft] };
    failedSave.Data.Jobs.Add(draftJob);
    failedQueue.Save();
    var draftDirectory = Directory.CreateDirectory(failedStorage.DirectoryPath(draft));
    var blockedSave = Directory.CreateDirectory(cleanupData.Location("workspace.json.new"));
    await failedQueue.Remove(draftJob);
    var refused = await failedStorage.Cleanup(failedStorage.PendingCleanup, delete: true);
    Check(failedQueue.StorageError != null && refused.Errors.Count == 1 && Directory.Exists(draftDirectory.FullName)
        && new Workspace(new WorkspaceFile(cleanupData), new OutputStorage()).Data.Jobs.Any(j => j.Id == draftJob.Id), "移除保存失败时保留原任务和断点");
    blockedSave.Delete();
    failedQueue.Save();
    await failedStorage.Cleanup(failedStorage.PendingCleanup, delete: true);
    Check(!Directory.Exists(draftDirectory.FullName) && failedQueue.StorageError == null, "重新保存后允许清理");

    var invalid = new TemporaryOutput(Guid.NewGuid(), chapter.Output.Path);
    var foreign = Path.Combine(dir, ".shiliu-" + invalid.Id.ToString("N"));
    File.WriteAllText(foreign, "not a work directory");
    var pendingState = new Workspace(new WorkspaceFile(cleanupData), new OutputStorage());
    pendingState.Data.PendingCleanup.Add(invalid);
    var pendingQueue = new TemporaryCleanup(pendingState, new TemporaryDirectory());
    var cleanupResult = await pendingQueue.Cleanup([invalid], delete: true);
    Check(cleanupResult.Errors.Count == 1 && pendingQueue.PendingCleanup.Length == 1 && File.Exists(foreign),
        "暂存目录被外部文件替换时保留登记与文件");

    // 与桌面调用约定一致，队列操作和清理回调串行执行。网络与磁盘仍由后台异步完成。
    var scheduler = new ConcurrentExclusiveSchedulerPair();
    try
    {
        await Task.Factory.StartNew(() => CheckMixedCleanup(dir, docs), CancellationToken.None,
            TaskCreationOptions.None, scheduler.ExclusiveScheduler).Unwrap();
    }
    finally { scheduler.Complete(); }
}
finally { Directory.Delete(dir, true); }

static async Task CheckMixedCleanup(string dir, Provider docs)
{
    // 两个独立处理方使用同一个公共队列。第二个只申请网络配额，无需声明任何分块能力。
    var mixedLocal = new LocalData(Path.Combine(dir, "mixed"));
    var mixedState = new Workspace(new WorkspaceFile(mixedLocal), new OutputStorage());
    mixedState.Data.Parallel = 1;
    var held = new DelayedCleanup(new TemporaryCleanup(mixedState, new TemporaryDirectory()));
    var network = new Bandwidth();
    network.Configure(16, 0, 2);
    var archiveSite = new Provider("archive", network);
    var mixedQueue = new DownloadQueue(new Sites([docs, archiveSite], []), mixedState, held, network);
    Job Document(string site) => new()
    {
        Directory = dir, Site = "library", Source = "docs", Title = site,
        Files = [new Entry(new(new(site, "paper"), Path.Combine(dir, site + ".pdf"), new()))]
    };
    var firstJob = Document("docs");
    var secondJob = Document("archive");
    mixedState.Data.Jobs.AddRange([firstJob, secondJob]);
    var firstPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var secondCleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var allIdle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    mixedQueue.Changed += () =>
    {
        if (firstJob.Finished != null && held.Busy)
            firstPublished.TrySetResult();
        if (secondJob.Finished != null && mixedState.Data.PendingCleanup.Count == 1)
            secondCleaned.TrySetResult();
        if (mixedQueue.Idle)
            allIdle.TrySetResult();
    };
    var timeout = TimeSpan.FromSeconds(5);
    using var heldSlot = await network.Acquire("docs.example", default);
    using var secondSlot = await network.Acquire("docs.example", default);
    mixedQueue.Pump();
    await firstPublished.Task.WaitAsync(timeout);
    Check(new Workspace(new WorkspaceFile(mixedLocal), new OutputStorage()).Data.PendingCleanup.Single().Id == firstJob.Files[0].Id
        && !mixedQueue.Idle, "普通文件发布和清理登记同时落盘，关窗仍需等待");
    mixedQueue.Pump();
    await archiveSite.Requested.Task.WaitAsync(timeout);
    Check(secondJob.State == Status.Running && !archiveSite.Acquired
        && secondJob.Files.Single().Phase == TransferPhase.WaitingForConnection,
        "慢清理期间另一站点获得任务槽并遵守共享主机预算");
    secondSlot.Dispose();
    await secondCleaned.Task.WaitAsync(timeout);
    mixedQueue.Shutdown();
    Check(archiveSite.Acquired && !mixedQueue.Idle && File.ReadAllText(secondJob.Files[0].Output.Path) == "archive",
        "部分能力站点独立完成发布，关窗等待第一份清理");
    held.Release.TrySetResult();
    await allIdle.Task.WaitAsync(timeout);
    Check(new Workspace(new WorkspaceFile(mixedLocal), new OutputStorage()).Data.PendingCleanup.Count == 0, "跨站任务完成后全部清理登记已撤销");
}

sealed class DelayedCleanup(ITemporaryStorage inner) : ITemporaryStorage
{
    public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool waiting;
    public bool Busy => waiting || inner.Busy;
    public string DirectoryPath(Entry file) => inner.DirectoryPath(file);
    public void Prepare(string path) => inner.Prepare(path);
    public TemporaryOutput[] PendingCleanup => inner.PendingCleanup;

    public async Task<(long Bytes, List<string> Errors)> Cleanup(IEnumerable<TemporaryOutput> records, bool delete)
    {
        if (!waiting)
        {
            waiting = true;
            await Release.Task;
            waiting = false;
        }
        return await inner.Cleanup(records, delete);
    }
}

sealed class Provider(string id, ITransferBudget? budget = null) : ISite
{
    public bool SupportsParallelDownloads { get; init; }
    public bool StableOutputs { get; init; }
    public bool SupportsParallelInspection { get; init; }
    public Func<Resource, CancellationToken, Task<Availability>>? Inspection { get; set; }
    public string Id => id;
    public string Name => id;
    public string? LoginTarget { get; set; }
    public Availability Result { get; set; } = new();
    public Exception? ResolveError { get; set; }
    public Exception? DownloadError { get; set; }
    public bool Matches(string input) => input == "12345";
    public IEnumerable<string> ExtractInputs(string text) => text.Contains(Id) ? ["12345"] : [];
    public Task<Catalog> Resolve(string input, CancellationToken ct) =>
        ResolveError != null ? throw ResolveError :
        Task.FromResult(new Catalog(Id, Id, input, null, new("root", Id), null, [], [], []));
    public Task<Availability> Inspect(Resource file, Options options, CancellationToken ct) =>
        Inspection?.Invoke(file, ct) ?? (LoginTarget == null ? Task.FromResult(Result) : throw new LoginRequired("授权", LoginTarget));
    public readonly TaskCompletionSource Requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Acquired { get; private set; }
    public async Task Download(Output output, string work, bool restart, IProgress<Transfer> progress, CancellationToken ct)
    {
        if (DownloadError != null) throw DownloadError;
        if (budget != null)
        {
            var slot = budget.Acquire("docs.example", ct);
            Requested.TrySetResult();
            using var lease = await slot;
            Acquired = true;
            await budget.Wait(id.Length, ct);
        }
        await File.WriteAllTextAsync(output.Path, id, ct);
    }
}
