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
}
finally { dir.Delete(true); }
