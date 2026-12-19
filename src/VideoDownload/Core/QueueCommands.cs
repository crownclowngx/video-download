namespace VideoDownload.Core;

public enum QueueResult { Applied, Stale, SaveFailed }

public sealed partial class DownloadQueue
{
    // 确认弹窗期间可能换号、改变选择、完成其他任务或出现同名文件。
    public QueueResult CommitSelection(Selection selection, Preflight report, string directory)
    {
        if (closing || !report.IsCurrent(selection, directory))
            return QueueResult.Stale;
        var readyFiles = report.Ready;
        var history = new OutputHistory(workspace.Data, sites);
        if (readyFiles.Any(item => workspace.Conflict(item.Output) != null
            || history.Match(item.Output) != OutputHistory.MatchKind.None))
            return QueueResult.Stale;

        var catalog = selection.Catalog;
        var title = catalog.Title;
        if (
            readyFiles.All(pair => !string.IsNullOrEmpty(pair.Node.File!.CountId))
            && readyFiles.Select(pair => pair.Node.File!.CountKey).Distinct().Count() == 1
            && readyFiles[0].Node.Title != title
        )
            title += " · " + readyFiles[0].Node.Title;
        var job = new Job
        {
            Title = title,
            Source = catalog.Source,
            Site = catalog.Site,
            Cover = catalog.Cover,
            Directory = directory,
            Files = readyFiles.Select(p => new Entry(p.Output)).ToList(),
        };
        var previous = workspace.Data.ProfilePreferences;
        var updated = new Dictionary<string, Options>(previous);
        selection.Remember(readyFiles.Select(p => p.Node), updated);
        workspace.Data.ProfilePreferences = updated;
        workspace.Data.Jobs.Add(job);
        if (!workspace.TrySave())
        {
            workspace.Data.Jobs.Remove(job);
            workspace.Data.ProfilePreferences = previous;
            Changed?.Invoke();
            return QueueResult.SaveFailed;
        }
        foreach (var item in readyFiles)
            selection.MarkSubmitted(item.Node);
        Changed?.Invoke();
        return QueueResult.Applied;
    }

    public QueueResult RetryFile(Guid jobId, Guid fileId)
    {
        var job = Jobs.FirstOrDefault(j => j.Id == jobId);
        var file = job?.Files.FirstOrDefault(f => f.Id == fileId);
        if (closing || job == null || job.Finished != null || file == null || running.ContainsKey(fileId)
            || file.State is not (Status.Failed or Status.Paused))
            return QueueResult.Stale;
        return ResumeFiles([file], false, job.BatchPaused && !job.Files.Any(e => e != file && e.State == Status.Paused)
            ? [job] : null);
    }

    private QueueResult ResumeFiles(Entry[] files, bool restart, Job[]? resetBatch = null)
    {
        if (files.Length == 0) return QueueResult.Stale;
        var before = files.Select(f => (File: f, f.State, f.Restart)).ToArray();
        foreach (var file in files)
        {
            file.Restart = restart;
            file.State = Status.Waiting;
        }
        foreach (var job in resetBatch ?? []) job.BatchPaused = false;
        var saved = workspace.TrySave();
        if (!saved)
        {
            foreach (var old in before)
            {
                old.File.State = old.State;
                old.File.Restart = old.Restart;
            }
            foreach (var job in resetBatch ?? []) job.BatchPaused = true;
        }
        Changed?.Invoke();
        return saved ? QueueResult.Applied : QueueResult.SaveFailed;
    }

    public QueueResult Resume(Job job, Status state, IReadOnlySet<Guid>? confirmed = null)
    {
        if (closing || job.Finished != null || !Jobs.Contains(job)
            || state == Status.Restart && confirmed == null
            || state is not (Status.Paused or Status.Failed or Status.Restart))
            return QueueResult.Stale;
        var files = job.Files.Where(f => f.State == state && !running.ContainsKey(f.Id)
            && (confirmed == null || confirmed.Contains(f.Id))).ToArray();
        return ResumeFiles(files, state == Status.Restart, job.BatchPaused && state == Status.Paused ? [job] : null);
    }

    public bool CanResumeBatch => Jobs.Any(j => j.Finished == null && j.BatchPaused && j.Files.Any(e => e.State == Status.Paused));

    public void SetBatchPaused(bool pause)
    {
        if (closing) return;
        if (pause)
        {
            foreach (var job in Jobs.Where(j => j.Finished == null && j.State is Status.Running or Status.Waiting).ToArray())
                Pause(job, true);
            return;
        }
        var batch = Jobs.Where(j => j.Finished == null && j.BatchPaused && j.Active == null).ToArray();
        var files = batch.SelectMany(j => j.Files).Where(f => f.State == Status.Paused).ToArray();
        ResumeFiles(files, false, batch);
    }
}
