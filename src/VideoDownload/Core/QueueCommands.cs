namespace VideoDownload.Core;

public enum QueueResult { Applied, Stale, SaveFailed }

public sealed partial class DownloadQueue
{
    // 历史只移除已归档任务。确认后重新核对整批，绝不扩大到新完成的任务或触发暂存清理。
    public QueueResult RemoveHistory(IReadOnlyCollection<Guid> jobIds)
    {
        if (closing || jobIds.Count == 0) return QueueResult.Stale;
        var ids = jobIds.ToHashSet();
        var remaining = new HashSet<Guid>(ids);
        foreach (var job in Jobs)
        {
            if (!ids.Contains(job.Id)) continue;
            if (!remaining.Remove(job.Id) || job.Finished == null ||
                job.Files.Any(file => !file.Done || running.ContainsKey(file.Id)))
                return QueueResult.Stale;
        }
        if (remaining.Count != 0) return QueueResult.Stale;

        var jobs = workspace.Data.Jobs;
        var before = jobs.ToArray();
        jobs.RemoveAll(job => ids.Contains(job.Id));
        var saved = workspace.TrySave();
        if (!saved)
        {
            jobs.Clear();
            jobs.AddRange(before);
        }
        Changed?.Invoke();
        return saved ? QueueResult.Applied : QueueResult.SaveFailed;
    }

    // 确认弹窗期间可能换号、改变选择、完成其他任务或出现同名文件。
    public QueueResult CommitSelection(Selection selection, Preflight report, string directory)
    {
        if (closing || !report.IsCurrent(selection, directory))
            return QueueResult.Stale;
        var readyFiles = report.Ready;
        var history = new OutputHistory(workspace, sites);
        if (!report.MatchesCurrentHistory(history) || readyFiles.Any(item => workspace.Conflict(item.Output) != null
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
        return ResumeFiles([file], false);
    }

    private QueueResult ResumeFiles(Entry[] files, bool restart)
    {
        if (files.Length == 0) return QueueResult.Stale;
        var before = files.Select(f => (File: f, f.State, f.Restart, f.BatchPaused, f.Failure)).ToArray();
        foreach (var file in files)
        {
            file.BatchPaused = false;
            file.Restart = restart;
            file.Failure = FailureKind.Unknown;
            file.State = Status.Waiting;
        }
        var saved = workspace.TrySave();
        if (!saved)
        {
            foreach (var old in before)
            {
                old.File.BatchPaused = old.BatchPaused;
                old.File.State = old.State;
                old.File.Restart = old.Restart;
                old.File.Failure = old.Failure;
            }
        }
        if (saved)
            foreach (var file in files)
                file.Error = "";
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
        return ResumeFiles(files, state == Status.Restart);
    }

    // 等取消完成再允许继续。此后单独重试的活动文件不影响同任务其他文件。
    private IEnumerable<Entry> BatchFiles() => Jobs.Where(j => j.Finished == null)
        .SelectMany(j => j.Files).Where(f => f.BatchPaused);

    public bool BatchPausePending => BatchFiles().Any(f => running.ContainsKey(f.Id));
    private IEnumerable<Entry> ResumableBatch() => BatchFiles().Where(f => f.State == Status.Paused);
    public bool CanResumeBatch => !BatchPausePending && ResumableBatch().Any();

    public void SetBatchPaused(bool pause)
    {
        if (closing || BatchPausePending) return;
        if (pause)
        {
            foreach (var job in Jobs.Where(j => j.Finished == null && j.State is Status.Running or Status.Waiting).ToArray())
                Pause(job, true);
            return;
        }
        ResumeFiles(ResumableBatch().ToArray(), false);
    }
}
