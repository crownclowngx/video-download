#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using VideoDownload.Core;
using VideoDownload.Infrastructure.Storage;
using System.Text.Json;
using System.Text.RegularExpressions;

static void Check(bool value, string name)
{
    if (!value) throw new Exception(name);
    Console.WriteLine("PASS " + name);
}

var dir = Directory.CreateTempSubdirectory("shiliu-workspace-");
try
{
    // 单工程编译可以检查依赖方向，额外约束易于回流的 UI 写入口。
    static string SourceRoot([System.Runtime.CompilerServices.CallerFilePath] string file = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "../src/VideoDownload"));
    var source = SourceRoot();
    var windows = Directory.EnumerateFiles(Path.Combine(source, "UI"), "*.cs", SearchOption.AllDirectories)
        .Append(Path.Combine(source, "MainWindow.cs"));
    var writes = new Regex(@"\b(?:queue\.Save|Jobs\.(?:Add|Insert|Remove|Clear)|MarkSubmitted|Remember)\s*\(|\b(?:entry|file)\.State\s*=(?!=)|\bProfilePreferences\s*=(?!=)");
    Check(!windows.Any(f => writes.IsMatch(File.ReadAllText(f))), "窗口不直接写任务、回滚偏好或调用队列保存");

    var local = new LocalData(dir.FullName);
    var path = local.Location("workspace.json");
    var initial = new Workspace(new WorkspaceFile(local), new OutputStorage());
    initial.Preferences.Dark = false;
    initial.Preferences.Limit = 8;
    initial.Preferences.SiteDownloadLimits["docs"] = 1;
    initial.Preferences.MediaToolDirectory = "custom";
    initial.Data.ProfilePreferences["book"] = new(Format: "pdf");
    var running = FileAt("original", Status.Running);
    var cleanup = new TemporaryOutput(Guid.NewGuid(), local.Location("saved.pdf"));
    initial.Data.PendingCleanup.Add(cleanup);
    initial.Data.Jobs.Add(Bundle(running));
    initial.Library.Set(new("library", "书", "book", null, new("root", "资料"), null, [], [], []), true);
    var restored = new Workspace(new WorkspaceFile(local), new OutputStorage());
    var resumed = restored.Jobs.Single();
    Check(resumed.Site == "library" && resumed.State == Status.Paused && resumed.Files.Single().Id == running.Id
        && resumed.Files.Single().Output.File.Site == "docs" && restored.Library.Items.Single().Site == "library"
        && restored.Data.PendingCleanup.Single() == cleanup && restored.OutputPreferences.ProfilePreferences["book"].Format == "pdf"
        && !restored.Preferences.Dark && restored.Preferences.MediaToolDirectory == "custom" && restored.Preferences.Limit == 8
        && restored.Preferences.DownloadLimit(new Documents()) == 1,
        "当前快照重启恢复独立入口与处理方、任务、清理、收藏、分组偏好和设置");
    foreach (var list in new[] { "Library", "Jobs" })
    {
        var data = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        data[list]![0]!.AsObject().Remove("Site");
        try { JsonSerializer.Deserialize<Settings>(data); throw new Exception("允许缺少入口"); }
        catch (JsonException) { Console.WriteLine($"PASS {list} 缺失绑定入口时拒绝重新路由"); }
    }
    File.WriteAllText(path, "{broken");
    var reservations = new OutputReservations();
    var workspace = new Workspace(new WorkspaceFile(local), new OutputStorage(reservations));
    Check(workspace.Data.Jobs.Count == 0 && File.ReadAllText(dir.GetFiles("workspace.json.*.bak").Single().FullName)
        == "{broken", "损坏快照原样备份");
    Entry FileAt(string key, Status state) => new(new(new("docs", key), local.Location(key + ".pdf"), new()))
        { State = state };
    Job Bundle(params Entry[] items) => new()
        { Source = "course", Site = "library", Directory = dir.FullName, Title = "讲义", Files = [..items] };
    var manual = Bundle(FileAt("manual", Status.Paused));
    var batch = Bundle(FileAt("batch", Status.Waiting));
    var retry = Bundle(FileAt("one", Status.Failed), FileAt("two", Status.Paused), FileAt("three", Status.Login));
    workspace.Data.Jobs.AddRange([manual, batch, retry]);
    var queue = new DownloadQueue(new Sites([], []), workspace, new TemporaryCleanup(workspace, new TemporaryDirectory()));
    {
        var history = new DownloadQueue(new Sites([], []), restored, new TemporaryCleanup(restored, new TemporaryDirectory()));
        var doc1 = FileAt("history", Status.Completed);
        File.WriteAllText(doc1.Output.Path, "讲义");
        var old = Bundle(doc1, FileAt("omitted", Status.Skipped));
        var other = Bundle(FileAt("another", Status.Completed));
        var latest = Bundle(FileAt("latest", Status.Completed));
        old.Finished = other.Finished = latest.Finished = DateTime.Now;
        restored.Data.Jobs.Insert(0, old);
        restored.Data.Jobs.Add(other);
        var before = restored.Jobs.ToArray();
        history.Save();
        var observations = new List<Job[]>();
        history.Changed += () => observations.Add(history.Jobs.ToArray());
        Check(history.RemoveHistory([]) == QueueResult.Stale &&
            history.RemoveHistory([old.Id, resumed.Id]) == QueueResult.Stale &&
            history.RemoveHistory([old.Id, Guid.NewGuid()]) == QueueResult.Stale &&
            observations.Count == 0 && history.Jobs.SequenceEqual(before), "批量移除拒绝空集、活动任务或缺失目标");
        var failure = Directory.CreateDirectory(path + ".new");
        Check(history.RemoveHistory([other.Id, old.Id]) == QueueResult.SaveFailed &&
            observations.Single().SequenceEqual(before) && history.StorageError != null &&
            new Workspace(new WorkspaceFile(local), new OutputStorage()).Jobs.Select(j => j.Id)
                .SequenceEqual(before.Select(j => j.Id)), "移除历史保存失败在通知前原序回滚，重启记录完整");
        failure.Delete();
        restored.Data.Jobs.Add(latest);
        Check(history.RemoveHistory([old.Id, other.Id, old.Id]) == QueueResult.Applied &&
            history.StorageError == null && observations.Count == 2 &&
            history.Jobs.SequenceEqual([resumed, latest]), "历史批量重试只移除确认的任务，保留同名新归档");
        var after = new Workspace(new WorkspaceFile(local), new OutputStorage());
        Check(after.Jobs.Select(j => j.Id).SequenceEqual([resumed.Id, latest.Id]) &&
            after.Data.PendingCleanup.Single() == cleanup && after.Library.Items.Count == 1 &&
            File.ReadAllText(doc1.Output.Path) == "讲义", "重启保留成品、收藏和既有清理记录");
        var countStore = new MemoryStore();
        var isolatedHistory = new Workspace(countStore, new TestStorage());
        isolatedHistory.Data.Jobs.AddRange([old, other]);
        var singleWrite = new DownloadQueue(new Sites([], []), isolatedHistory,
            new TemporaryCleanup(isolatedHistory, new TemporaryDirectory()));
        Check(singleWrite.RemoveHistory([old.Id, other.Id]) == QueueResult.Applied && countStore.Writes == 1,
            "批量移除多条历史只保存一次");
    }
    var mixed = Bundle(FileAt("manual-part", Status.Paused), FileAt("batch-part", Status.Waiting));
    workspace.Data.Jobs.Add(mixed);
    queue.SetBatchPaused(true);
    var pausedState = new Workspace(new WorkspaceFile(local), new OutputStorage());
    var reopened = new DownloadQueue(new Sites([], []), pausedState, new TemporaryCleanup(pausedState, new TemporaryDirectory()));
    var mixedFiles = reopened.Jobs.Single(j => j.Id == mixed.Id).Files;
    var fault = Directory.CreateDirectory(path + ".new");
    reopened.SetBatchPaused(false);
    Check(reopened.CanResumeBatch && reopened.StorageError != null && mixedFiles.All(f => f.State == Status.Paused),
        "批量恢复保存失败时保留暂停来源");
    fault.Delete();
    reopened.SetBatchPaused(false);
    Check(!reopened.CanResumeBatch && reopened.StorageError == null
        && mixedFiles.Select(f => f.State).SequenceEqual([Status.Paused, Status.Waiting]),
        "重启后按文件区分同任务内手动暂停与批量暂停");
    queue.SetBatchPaused(false);
    Check(manual.State == Status.Paused && batch.State == Status.Waiting, "批量恢复不带动手动暂停的任务");
    queue.Resume(retry, Status.Failed);
    Check(retry.Files.Select(e => e.State).SequenceEqual([Status.Waiting, Status.Paused, Status.Login]),
        "重试只恢复失败项");
    var blocked = Directory.CreateDirectory(path + ".new");
    queue.Save();
    queue.Pump();
    Check(queue.StorageError != null && batch.State == Status.Waiting && queue.Idle, "保存故障阻止调度");
    blocked.Delete();
    queue.Save();
    Check(queue.StorageError == null && new Workspace(new WorkspaceFile(local), new OutputStorage()).Data.Jobs.Single(j => j.Id == retry.Id)
        .Files[0].State == Status.Waiting, "存储恢复后同一工作区写入最新状态");
    var file = retry.Files[1];
    retry.Files[0].State = Status.Failed;
    blocked = Directory.CreateDirectory(path + ".new");
    Check(queue.RetryFile(retry.Id, file.Id) == QueueResult.SaveFailed && file.State == Status.Paused,
        "重试保存失败先还原原状态");
    blocked.Delete();
    Check(queue.RetryFile(retry.Id, file.Id) == QueueResult.Applied && file.State == Status.Waiting
        && retry.Files[0].State == Status.Failed, "单项重试不扩大到任务内其他文件");
    Check(queue.RetryFile(retry.Id, retry.Files[2].Id) == QueueResult.Stale
        && queue.RetryFile(manual.Id, file.Id) == QueueResult.Stale, "不能绕过登录或重试其他任务的文件");
    retry.Files[0].State = retry.Files[2].State = Status.Restart;
    Check(queue.Resume(retry, Status.Restart) == QueueResult.Stale, "未指定确认范围不能重下");
    queue.Resume(retry, Status.Restart, new HashSet<Guid> { retry.Files[0].Id });
    Check(retry.Files[0].Restart && retry.Files[2].State == Status.Restart, "重下确认只覆盖已确认的文件");

    var sites = new Sites([new Documents()], []);
    var commits = new DownloadQueue(sites, workspace, new TemporaryCleanup(workspace, new TemporaryDirectory()));
    int notifications = 0, storageChanges = 0;
    commits.Changed += () => notifications++;
    workspace.StorageChanged += () => storageChanges++;
    var bookmark = new Catalog("docs", "资料", "bookmark", null, new("root", "资料"), null, [], [], []);
    workspace.Data.Dark = false;
    Check(workspace.SavePreferences() && workspace.Library.Set(bookmark, true)
        && workspace.Library.Set(bookmark, true) && workspace.Library.Items.Count == 1
        && !new Workspace(new WorkspaceFile(local), new OutputStorage()).Data.Dark && storageChanges == 0 && notifications == 0,
        "设置、收藏及重复收藏不触发队列变更");
    blocked = Directory.CreateDirectory(path + ".new");
    Check(!workspace.Library.Remove(workspace.Library.Items.Single()) && workspace.Library.Items.Count == 1
        && storageChanges == 1 && workspace.StorageError != null, "删除收藏保存失败回滚并报告存储故障");
    blocked.Delete();
    Check(workspace.Library.Set(bookmark, false) && new Workspace(new WorkspaceFile(local), new OutputStorage()).Library.Items.Count == 0
        && storageChanges == 2 && workspace.StorageError == null && notifications == 0,
        "存储恢复单独通知，收藏不借用队列事件");
    var doc = new Resource("docs", "book", "讲义", "pdf", "", "", "doc")
        { Profile = new("export", Formats: [new("pdf", "文档", "pdf")]) };
    var node = new Node("book", "book") { File = doc };
    var selection = new Selection(new("library", "课程", "source", null, node, null, [node.Id], [], []), workspace.Data);
    var memory = new MemoryStore();
    var disk = new TestStorage();
    var isolated = new Workspace(memory, disk);
    var simulated = await Preflight.Check(selection, dir.FullName, sites, isolated, default);
    Check(disk.Checked && simulated.Renamed.Count == 1 && simulated.Ready.Single().Output.Path.EndsWith("book (2).pdf"),
        "独立存储能力提供占用与空间检查，公共流程决定另存名");
    isolated.SavePreferences();
    Check(memory.Writes == 1, "内存存储可独立替换工作区文件");
    Task<Preflight> CheckPlan() => Preflight.Check(selection, dir.FullName, sites, workspace, default);
    QueueResult Commit(Preflight report) => commits.CommitSelection(selection, report, dir.FullName);
    var expired = await CheckPlan();
    await selection.RefreshIdentity("campus", default);
    Check(Commit(expired) == QueueResult.Stale, "换号后原清单失效，即使输出路径保持不变");
    var report = await CheckPlan();
    var target = report.Ready.Single().Output.Path;
    reservations.Replace([target]);
    var renamed = await CheckPlan();
    Check(Commit(report) == QueueResult.Stale && renamed.Renamed.Count == 1 && renamed.Ready.Single().Output.Path != target,
        "外部占用使原确认失效，独立文档预检按规则另存");
    reservations.Replace([]);
    File.WriteAllText(target, "other");
    Check(Commit(report) == QueueResult.Stale && File.ReadAllText(target) == "other", "确认期间新增文件不能静默改名");
    report = await CheckPlan();
    int observed = 0;
    commits.Changed += () => observed = commits.Jobs.Count;
    int count = commits.Jobs.Count;
    blocked = Directory.CreateDirectory(path + ".new");
    Check(Commit(report) == QueueResult.SaveFailed && observed == count && !selection.IsSubmitted(node)
        && workspace.Data.ProfilePreferences.Count == 0, "通知前回滚任务和偏好，保留原选择");
    blocked.Delete();
    Check(Commit(report) == QueueResult.Applied && observed == count + 1 && selection.IsSubmitted(node)
        && commits.Jobs.Last().Files.Single().Output == report.Ready.Single().Output
        && new Workspace(new WorkspaceFile(local), new OutputStorage()).Data.ProfilePreferences.Count == 1 && Commit(report) == QueueResult.Stale,
        "解除故障后按确认路径提交一次，偏好随任务保存");

    foreach (var k in new[] { 1, 2, 4 })
    {
        var limiter = new Documents();
        var limited = new Workspace(new MemoryStore(), new OutputStorage());
        limited.Data.Parallel = 5;
        limited.Data.FilesPerJob = 4;
        limited.Data.SiteDownloadLimits["docs"] = k;
        var scheduler = new DownloadQueue(new Sites([limiter], []), limited,
            new TemporaryCleanup(limited, new TemporaryDirectory()));
        for (int i = 0; i < 3; i++)
            limited.Data.Jobs.Add(Bundle(Enumerable.Range(1, 3)
                .Select(n => FileAt($"limit-{k}-{i}-{n}", Status.Waiting)).ToArray()));
        var files = limited.Jobs.SelectMany(j => j.Files).ToList();
        scheduler.Pump();
        scheduler.Pump();
        Check(files.Count(e => e.State == Status.Running) == k && files.Count(e => e.State == Status.Waiting) == 9 - k,
            $"跨三个清单共享 {k} 个文档空位，重复调度不超发");
        // 生产队列在 UI 上下文串行更新。无 UI 的测试按次放行后台结果。
        for (int n = 0; n < k; n++)
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Saved() => changed.TrySetResult();
            scheduler.Changed += Saved;
            limiter.Stops[n].SetResult();
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            scheduler.Changed -= Saved;
        }
        scheduler.Pump();
        Check(scheduler.Idle && files.All(e => e.State == Status.Paused) && limiter.Calls == k,
            "资料站限流后待执行文件全部暂停，无额外请求");
    }
}
finally { dir.Delete(true); }

sealed class MemoryStore : IWorkspaceStore
{
    public int Writes { get; private set; }
    public Settings Load() => new();
    public void Save(Settings snapshot) => Writes++;
}

sealed class TestStorage : IOutputStorage
{
    public bool Checked { get; private set; }
    public bool Exists(string path) => Path.GetFileName(path) == "book.pdf";
    public (long Length, DateTime WriteUtc)? Inspect(string path) => null;
    public void CheckDirectory(string directory, long estimated) => Checked = true;
}

sealed class Documents : ISite
{
    public int? DefaultDownloadLimit => 2;
    public bool SupportsParallelDownloads => true;
    public readonly TaskCompletionSource[] Stops = Enumerable.Range(0, 4)
        .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
    public int Calls;
    public string Id => "docs";
    public string Name => "资料站";
    public bool Matches(string input) => true;
    public Task<Catalog> Resolve(string input, CancellationToken token) => throw new NotSupportedException();
    public Task<Availability> Inspect(Resource file, Options options, CancellationToken token) =>
        Task.FromResult(new Availability());
    public async Task Download(Output output, string work, bool allowRestart, IProgress<Transfer> progress,
        CancellationToken token)
    {
        var index = Interlocked.Increment(ref Calls) - 1;
        await Stops[index].Task.WaitAsync(token);
        throw new SitePauseRequired("暂时限制访问");
    }
}
