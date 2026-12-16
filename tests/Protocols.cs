#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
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
    // 固定的旧版 JSON，不能用当前版本记录序列化冒充。
    File.WriteAllText(local.Location("workspace.json"), """
        {"Preferences":{"bili":{"Mode":2,"Audio":"FLAC","Container":"MP4"}},
         "Jobs":[{"Title":"旧任务","Directory":".","Source":"av1","Files":[
          {"State":2,"Output":{"Path":"frozen.m4a","File":{"Site":"bili","Key":"1:2:0:0:4:media:",
          "Type":"视频","Extension":"mp4","CountId":"1","Unit":"P","Media":true},
          "Options":{"Mode":2,"Container":"MP4","Audio":"AAC"}}}]},
          {"Title":"历史","Directory":".","Source":"av2","Finished":"2026-01-01T00:00:00","Files":[]}]}
        """);
    var workspace = new Workspace(local);
    workspace.Save();
    var saved = new Workspace(local).Data;
    var old = saved.Jobs.First().Files.Single();
    Check(old.State == Status.Paused && old.Output.Path == "frozen.m4a"
        && old.Output.Options.Audio == "AAC" && old.Output.Options.Format == ""
        && saved.Jobs.Last().Finished != null && saved.Preferences["bili"].Audio == "FLAC",
        "旧任务、成品路径、暂停状态、历史和偏好往返兼容");

    var tables = new OutputProfile("data", Formats: [
        new("csv", "表格", "csv"), new("json", "结构化数据", "json")]);
    var data = new Resource("docs", "d1", "资料", "csv", "1", "场", TypeId: "data") { Profile = tables };
    var pdf = new Resource("docs", "pdf", "资料", "pdf", "1", "场", TypeId: "handout");
    var audio = new Resource("tapes", "record", "录音", "m4a", "1", "场", Media: true, TypeId: "sound")
    {
        Profile = new("recording", Modes: [MediaMode.Audio],
            AudioFiles: [new("AAC", "AAC", "m4a"), new("FLAC", "无损", "flac")]),
    };
    var a = Item("a", data);
    var captions = new Resource("docs", "text", "字幕", "srt", "1", "场", TypeId: "caption")
    {
        Profile = new("captions", Formats: [new("srt", "字幕", "srt"), new("ass", "字幕", "ass")]),
    };
    var language = Session(Item("en", captions));
    language.SetBatch(captions, new(Format: "ass"));
    Check(language.Plan(dir).Single().Output.Path.EndsWith(".ass"), "同名格式按标识选择后缀");
    var legacyAudio = audio with { Site = "bili" };
    var initial = new Settings { DefaultOptions = new(MediaMode.Audio, Audio: "FLAC") };
    Check(Session(Item("audio", audio), initial).Plan(dir).Single().Output.Path.EndsWith(".flac")
        && Session(Item("audio", legacyAudio), saved).Plan(dir).Single().Output.Path.EndsWith(".flac"),
        "全局默认和旧站点偏好按适用能力回填");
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
    s.SetBatch(audio, new(MediaMode.Audio, 1080, "HEVC", Audio: "FLAC"));
    var plan = s.Plan(dir);
    Check(plan.Select(p => Path.GetExtension(p.Output.Path)).SequenceEqual([".json", ".csv", ".flac", ".pdf"])
        && s.For(c).Codec == "" && s.For(c).MaxHeight == 0 && s.For(c).Container == "",
        "固定讲义、纯音频、数据格式及逐文件覆盖互不影响");
    s.Remember(plan.Select(p => p.Output));
    workspace.Save();
    var reopened = Session(root, new Workspace(local).Data);
    Check(reopened.For(b).Format == "json" && reopened.For(c).Audio == "FLAC", "按站点、类型和配置组保存批量偏好");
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
        LoaderSite = "tapes", OptionalType = new(audio.Kind, "录音", false),
        Load = _ => throw new LoginRequired("登录"),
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
    var refresh = 0;
    var reloadable = new Node("translations", "翻译")
    {
        OptionalType = new(captions.Kind, "字幕"),
        Load = _ => ++refresh == 2 ? throw new IOException("测试刷新失败")
            : Task.FromResult(new List<Node> { Item("lang", captions) }),
    };
    var refreshSelection = Session(reloadable);
    await reloadable.Expand(default);
    try { await reloadable.RefreshFiles(default); }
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
    var dup = new Node("dups", "重复");
    dup.Children.AddRange([a, Item("second", data with { Type = "重命名" }, "a"),
        Item("third", data, "另存"), Item("fourth", data with { Key = "other" }, "a")]);
    var duplicates = Session(dup);
    var result = await Inspect(duplicates);
    Check(result.Ready.Count == 3 && result.Problems.Count == 1 && result.Renamed.Count == 1,
        "同批精确去重，异路径保留，异资源重名另存");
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
    otherLabel.SetBatch(data, new(Format: "unknown"));
    Check((await Inspect(otherLabel)).Ready.Count == 0, "明确规格失效不可静默替换");
}
finally { Directory.Delete(dir, true); }

sealed class Provider(string id) : ISite
{
    public string Id => id;
    public string Name => id;
    public Availability Result { get; set; } = new();
    public bool Matches(string input) => false;
    public Task<Catalog> Resolve(string input, CancellationToken ct) => throw new NotSupportedException();
    public Task<Availability> Inspect(Resource file, Options options, CancellationToken ct) => Task.FromResult(Result);
    public Task Download(Output output, string work, bool restart, IProgress<Transfer> progress, CancellationToken ct)
        => throw new NotSupportedException();
}
