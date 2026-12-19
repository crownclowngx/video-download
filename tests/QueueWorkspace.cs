#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using VideoDownload.Core;
using VideoDownload.Infrastructure.Storage;

static void Check(bool value, string name)
{
    if (!value) throw new Exception(name);
    Console.WriteLine("PASS " + name);
}

var dir = Directory.CreateTempSubdirectory("shiliu-workspace-");
try
{
    var local = new LocalData(dir.FullName);
    var path = local.Location("workspace.json");
    File.WriteAllText(path, "{broken");
    var workspace = new Workspace(local);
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
    var queue = new DownloadQueue(new Sites([], []), workspace, new TemporaryCleanup(workspace));
    queue.Pause(batch, true);
    queue.Resume(batch, Status.Paused);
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
    Check(queue.StorageError == null && new Workspace(local).Data.Jobs.Single(j => j.Id == retry.Id)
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
    var commits = new DownloadQueue(sites, workspace, new TemporaryCleanup(workspace));
    int notifications = 0, storageChanges = 0;
    commits.Changed += () => notifications++;
    workspace.StorageChanged += () => storageChanges++;
    var bookmark = new Catalog("docs", "资料", "bookmark", null, new("root", "资料"), null, [], [], []);
    workspace.Data.Dark = false;
    Check(workspace.SavePreferences() && workspace.Library.Set(bookmark, sites, true)
        && workspace.Library.Set(bookmark, sites, true) && workspace.Library.Items.Count == 1
        && !new Workspace(local).Data.Dark && storageChanges == 0 && notifications == 0,
        "设置、收藏及重复收藏不触发队列变更");
    blocked = Directory.CreateDirectory(path + ".new");
    Check(!workspace.Library.Remove(workspace.Library.Items.Single()) && workspace.Library.Items.Count == 1
        && storageChanges == 1 && workspace.StorageError != null, "删除收藏保存失败回滚并报告存储故障");
    blocked.Delete();
    Check(workspace.Library.Set(bookmark, sites, false) && new Workspace(local).Library.Items.Count == 0
        && storageChanges == 2 && workspace.StorageError == null && notifications == 0,
        "存储恢复单独通知，收藏不借用队列事件");
    var doc = new Resource("docs", "book", "讲义", "pdf", "", "", "doc")
        { Profile = new("export", Formats: [new("pdf", "文档", "pdf")]) };
    var node = new Node("book", "book") { File = doc };
    var selection = new Selection(new("library", "课程", "source", null, node, null, [node.Id], [], []), workspace.Data);
    Task<Preflight> CheckPlan() => Preflight.Check(selection, dir.FullName, sites, workspace, default);
    QueueResult Commit(Preflight report) => commits.CommitSelection(selection, report, dir.FullName);
    var expired = await CheckPlan();
    await selection.RefreshIdentity("campus", default);
    Check(Commit(expired) == QueueResult.Stale, "换号后原清单失效，即使输出路径保持不变");
    var report = await CheckPlan();
    var target = report.Ready.Single().Output.Path;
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
        && new Workspace(local).Data.ProfilePreferences.Count == 1 && Commit(report) == QueueResult.Stale,
        "解除故障后按确认路径提交一次，偏好随任务保存");
}
finally { dir.Delete(true); }

sealed class Documents : ISite
{
    public string Id => "docs";
    public string Name => "资料站";
    public bool Matches(string input) => true;
    public Task<Catalog> Resolve(string input, CancellationToken token) => throw new NotSupportedException();
    public Task<Availability> Inspect(Resource file, Options options, CancellationToken token) =>
        Task.FromResult(new Availability());
    public Task Download(Output output, string work, bool allowRestart, IProgress<Transfer> progress,
        CancellationToken token) => throw new Exception("提交测试不得启动下载");
}
