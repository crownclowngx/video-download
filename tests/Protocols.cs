#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Text.Json;
using System.Text.Json.Nodes;
using VideoDownload.Core;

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
    var workspace = new Workspace(local);
    Check(workspace.Data.Jobs.Count == 0 && workspace.Data.ProfilePreferences.Count == 0,
        "新工作区没有任务和分组偏好");

    var tables = new OutputProfile("data", Formats: [
        new("csv", "表格", "csv"), new("json", "结构化数据", "json")]);
    var data = new Resource("docs", "d1", "资料", "csv", "1", "场", TypeId: "data") { Profile = tables };
    var pdf = new Resource("docs", "pdf", "资料", "pdf", "1", "场", TypeId: "handout");
    var audio = new Resource("tapes", "record", "录音", "m4a", "1", "场", TypeId: "sound", Media: true)
    {
        Profile = new("recording", Media: new(Modes: [MediaMode.Audio],
                AudioFiles: [new("AAC", "AAC", "m4a"), new("FLAC", "无损", "flac")])),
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
        && s.For(c).Media!.Codec == "" && s.For(c).Media!.MaxHeight == 0 && s.For(c).Media!.Container == "",
        "固定讲义、纯音频、数据格式及逐文件覆盖互不影响");
    s.Remember(plan.Select(p => p.Output));
    workspace.Save();
    var reopened = Session(root, new Workspace(local).Data);
    Check(reopened.For(b).Format == "json" && reopened.For(c).Media!.Audio == "FLAC", "按站点、类型和配置组保存批量偏好");
    reopened.Restore(plan.Select(p => p.Output));
    reopened.SetBatch(data, new(Format: "json"));
    Check(reopened.For(b).Format == "csv", "按稳定引用回填文件规格");
    reopened.Override(b, null);
    Check(reopened.For(b).Format == "json", "明确恢复统一设置");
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
        LoadPage = _ => Task.FromResult(new ChildPage([Item("slides", pdf with { Key = expired ? "new" : "old" })])),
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
    Check(partial.Ready.Single().Node.Id == "slides" && partial.Ready.Single().Output.File.Key == "new"
        && partial.Problems.Count == 1,
        "单选旧附件刷新失败时只允许确认提交其余公开文件");

    expired = false;
    split.Submitted.Add("slides");
    await split.ResolveSelected(default);
    Check((await Inspect(split)).Ready.Single().Node.Id == "stale", "刷新重试不重复提交独立目录");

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
        s.Submitted.Add(entry.Node.Id);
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
        Title = "录音", Source = "sample", Directory = dir,
        Files = [new Entry(recording) { State = Status.Paused }],
    });
    workspace.Data.Jobs.Add(new Job
    {
        Title = "existing", Source = "sample", Directory = dir,
        Files = [new Entry(result.Ready[0].Output)],
    });
    workspace.Save();
    var roundTrip = new Workspace(local);
    Check(!File.ReadAllText(local.Location("workspace.json")).Contains("结构化数据")
        && roundTrip.Data.Jobs.Last().Files.Single().Output.Options.Format == "csv"
        && roundTrip.Data.Jobs.Last().Files.Single().Output.File.Profile == null,
        "仅持久化输出意图，候选能力不写入任务");
    var paused = roundTrip.Data.Jobs.First().Files.Single();
    Check(paused.State == Status.Paused && paused.Output.Path == recording.Path
        && paused.Output.Options == recording.Options && paused.Output.File.Kind == audio.Kind,
        "暂停任务重启后保留路径、有效规格和类型标识");
    var queued = roundTrip.Data.Jobs.Last().Files.Single();
    queued.State = Status.Login;
    queued.LoginSite = "tapes";
    roundTrip.Save();
    var afterLogin = new Workspace(local);
    var queue = new DownloadQueue(sites, afterLogin, new Bandwidth());
    var pending = afterLogin.Data.Jobs.Last().Files.Single();
    queue.Authenticated("docs");
    Check(pending.State == Status.Login, "错误的身份不能解除登录阻塞");
    queue.Authenticated("tapes");
    Check(pending.State == Status.Waiting && afterLogin.Data.Jobs[0].Files[0].State == Status.Paused,
        "跨站登录目标持久化，恢复不改变手动暂停");
    var otherLabel = Session(Item("a", data with { Type = "换个名称" }));
    Check((await Preflight.Check(otherLabel, dir, sites, roundTrip, default)).Problems.Count == 1,
        "跨进程去重忽略显示名和候选能力");
    // 用上一版工作区的平铺选项覆盖测试快照，验证迁移只影响选项。
    var snapshot = local.Location("workspace.json");
    var legacy = JsonNode.Parse(File.ReadAllBytes(snapshot))!;
    var legacyAudio = new { Mode = 2, Audio = "FLAC", AudioTrack = "main", AudioBitrate = 192000, Format = "" };
    legacy["Jobs"]![0]!["Files"]![0]!["Output"]!["Options"] = JsonSerializer.SerializeToNode(legacyAudio);
    legacy["Jobs"]![1]!["Files"]![0]!["Output"]!["Options"] = new JsonObject
        { ["Mode"] = 0, ["Format"] = "csv" };
    legacy["ProfilePreferences"]![OptionGroup.For(audio).PreferenceKey] = JsonSerializer.SerializeToNode(legacyAudio);
    legacy["DefaultOptions"] = new JsonObject
        { ["Mode"] = 0, ["Container"] = "MKV", ["MaxHeight"] = 720, ["FrameRate"] = 24, ["EmbedChapters"] = true };
    File.WriteAllText(snapshot, legacy.ToJsonString());
    var migrated = new Workspace(local);
    var previousAudio = migrated.Data.Jobs[0].Files.Single().Output;
    Check(previousAudio.Options.Media is { Mode: MediaMode.Audio, Audio: "FLAC", AudioTrack: "main", AudioBitrate: 192000 }
        && migrated.Data.Jobs[1].Files.Single().Output.Options == new Options(Format: "csv")
        && migrated.Data.DefaultOptions?.Media is { Container: "MKV", MaxHeight: 720, FrameRate: 24, EmbedChapters: true }
        && Session(Item("audio", audio), migrated.Data).Batch(audio) == previousAudio.Options,
        "旧工作区恢复媒体任务、非媒体格式及两级偏好");
    migrated.Save();
    var saved = new Workspace(local);
    var again = Session(Item("c", audio));
    again.Restore([previousAudio]);
    Check(again.Plan(dir).Single().Output.Options == previousAudio.Options
        && (await Preflight.Check(again, dir, sites, saved, default)).Problems.Count == 1
        && (await Preflight.Check(otherLabel, dir, sites, saved, default)).Problems.Count == 1,
        "迁移后重启仍可按历史有效规格判重");
    otherLabel.SetBatch(data, new(Format: "unknown"));
    Check((await Inspect(otherLabel)).Ready.Count == 0, "明确规格失效不可静默替换");
}
finally { Directory.Delete(dir, true); }

sealed class Provider(string id) : ISite
{
    public string Id => id;
    public string Name => id;
    public string? LoginTarget { get; set; }
    public Availability Result { get; set; } = new();
    public bool Matches(string input) => false;
    public Task<Catalog> Resolve(string input, CancellationToken ct) => throw new NotSupportedException();
    public Task<Availability> Inspect(Resource file, Options options, CancellationToken ct) =>
        LoginTarget == null ? Task.FromResult(Result) : throw new LoginRequired("授权", LoginTarget);
    public Task Download(Output output, string work, bool restart, IProgress<Transfer> progress, CancellationToken ct)
        => throw new NotSupportedException();
}
