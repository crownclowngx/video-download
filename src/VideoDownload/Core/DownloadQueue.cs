using System.Security.Cryptography;

namespace VideoDownload.Core;

/// <summary>
/// 队列拥有调度与文件状态，站点拥有实际下载步骤。所有状态迁移在调用方的 UI 上下文串行完成。
/// 按文件登记运行实例。仅在处理方允许时并发执行同一任务的多个文件。
/// </summary>
public sealed partial class DownloadQueue(Sites sites, Workspace workspace, ITemporaryStorage temporary,
    ITransferMonitor? monitor = null)
{
    private readonly Dictionary<Guid, CancellationTokenSource> running = [];
    private bool closing;
    private readonly JobRotation rotation = new();
    public bool Idle => running.Count == 0 && !temporary.Busy;
    public string? StorageError => workspace.StorageError;
    public event Action? Changed;
    public IReadOnlyList<Job> Jobs { get; } = workspace.Jobs;

    /// <summary>
    /// 状态保存失败时阻止新任务启动。现有临时文件保留，等待存储恢复。
    /// </summary>
    public void Save()
    {
        workspace.TrySave();
        Changed?.Invoke();
    }

    public void Prioritize(Job job)
    {
        if (job.State != Status.Waiting || !workspace.Data.Jobs.Remove(job))
            return;
        rotation.Prioritize(job);
        workspace.Data.Jobs.Insert(0, job);
        Save();
    }

    /// <summary>
    /// 在启动或队列变化后调度。Run 在第一次异步等待之前登记占用，重复调度不会启动相同任务。
    /// </summary>
    public void Pump()
    {
        var jobs = Jobs.Where(j => j.Finished == null).ToList();
        var occupied = jobs.Count(j => j.Active != null);
        var maxJobs = Math.Clamp(workspace.Data.Parallel, 1, 5);
        var maxFiles = Math.Clamp(workspace.Data.FilesPerJob, 1, 4);
        var counts = jobs.SelectMany(j => j.Files).Where(e => e.State == Status.Running)
            .GroupBy(e => e.Output.File.Site).ToDictionary(g => g.Key, g => g.Count());
        // 先给每个任务一次机会，再给已有任务补位。调低上限不会中断在途文件。
        for (int round = 0; round < maxFiles; round++)
        {
            foreach (var job in rotation.Order(jobs).ToArray())
            {
                if (closing || StorageError != null)
                    return;
                var active = job.Files.Where(e => e.State == Status.Running).ToArray();
                if (active.Length != round || round == 0 && occupied >= maxJobs)
                    continue;
                var file = job.Files.FirstOrDefault(e => e.State == Status.Waiting &&
                    (!sites.All.TryGetValue(e.Output.File.Site, out var owner)
                        || counts.GetValueOrDefault(owner.Id) < workspace.Data.DownloadLimit(owner)));
                if (file == null || running.ContainsKey(file.Id))
                    continue;
                if (round > 0 && (active.Any(e => e.Output.File.Site != file.Output.File.Site)
                    || sites.All.GetValueOrDefault(file.Output.File.Site)?.SupportsParallelDownloads != true))
                    continue;
                if (round == 0) occupied++;
                var handler = file.Output.File.Site;
                counts[handler] = counts.GetValueOrDefault(handler) + 1;
                _ = Run(job, file);
            }
        }
    }

    /// <summary>
    /// 手动暂停和批量暂停分别记录。批量操作不得隐式丢弃不可续传的文件或打断正在发布的成品。
    /// </summary>
    public void Pause(Job job, bool batch = false)
    {
        if (closing || job.Finished != null || !Jobs.Contains(job)) return;
        if (batch && job.Files.Any(e => e.State == Status.Running
            && e.Progress?.Recovery is Recovery.Restart or Recovery.Step))
            return;
        foreach (var entry in job.Files)
        {
            if (entry.State == Status.Waiting)
            {
                entry.BatchPaused = batch;
                entry.State = Status.Paused;
            }
            else if (running.TryGetValue(entry.Id, out var run) && !run.IsCancellationRequested)
            {
                entry.BatchPaused = batch;
                run.Cancel();
            }
        }
        Save();
    }

    /// <summary>
    /// 登录只解除匹配站点的身份阻塞。下载重新执行时还要复查媒体权限和资源版本。
    /// </summary>
    public void Authenticated(string site)
    {
        foreach (
            var entry in Jobs.SelectMany(j => j.Files)
                .Where(e => e.State == Status.Login && e.RequiredSite == site)
        )
            entry.State = Status.Waiting;
        Save();
    }

    /// <summary>
    /// 停止接收新工作，向运行中的网络请求和媒体进程传递取消信号。窗口等待 Idle 后再销毁容器。
    /// </summary>
    public void Shutdown()
    {
        closing = true;
        foreach (var pair in running.ToArray())
            pair.Value.Cancel();
        Save();
    }

    public async Task Skip(Job job, Entry file)
    {
        if (!Jobs.Contains(job) || !job.Files.Contains(file) || file.Done || file.State == Status.Running)
            return;
        file.BatchPaused = false;
        file.State = Status.Skipped;
        Finish(job);
        await Retire([file]);
    }

    public async Task Remove(Job job)
    {
        if (job.Files.Any(e => running.ContainsKey(e.Id)))
            return;
        if (!workspace.Data.Jobs.Remove(job)) return;
        rotation.Forget(job);
        await Retire(job.Files.Where(file => !file.Done));
    }

    // 所有状态先一起落盘，再释放对应的暂存。下一次启动只恢复尚未清理的记录。
    private async Task Retire(IEnumerable<Entry> files)
    {
        var records = files.Select(TemporaryOutput.For).ToArray();
        var pending = workspace.Data.PendingCleanup;
        pending.AddRange(records.Except(pending).ToArray());
        if (!workspace.TrySave())
        {
            Changed?.Invoke();
            return;
        }

        // 先登记清理占用，再通知窗口补位。清理结束时再通知等待空闲的调用方。
        var cleanup = temporary.Cleanup(records, delete: true);
        if (!cleanup.IsCompleted)
            Changed?.Invoke();
        await cleanup;
        Changed?.Invoke();
    }

    private record Publication(long Length, string Sha256);

    /// <summary>以只读方式计算文件标识。取消发生在文件发布前时，原暂存成品仍留在工作目录。</summary>
    private static async Task<Publication> Fingerprint(string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        return new(file.Length, Convert.ToHexString(await SHA256.HashDataAsync(file, ct)));
    }

    /// <summary>
    /// 只有暂存已移走且目标文件完全匹配发布记录时，才认领磁盘文件为本任务的成品。
    /// 普通同名文件、未完成移动和损坏记录都继续按目标冲突处理。
    /// </summary>
    private static async Task<bool> WasPublished(
        string target, string staging, string journal, CancellationToken ct)
    {
        if (File.Exists(staging) || !File.Exists(journal))
            return false;
        Publication? expected;
        try
        {
            expected = JsonSerializer.Deserialize<Publication>(await File.ReadAllBytesAsync(journal, ct));
        }
        catch (JsonException) { return false; }
        return expected is { Length: > 0 } && new FileInfo(target).Length == expected.Length
            && await Fingerprint(target, ct) == expected;
    }

    private void Finish(Job job)
    {
        if (job.Files.All(f => f.Done))
        {
            job.Finished = DateTime.Now;
            rotation.Forget(job);
        }
    }

    /// <summary>
    /// 单个文件的完整生命周期。下载、校验、合并放到后台，回到原上下文更新队列并持久化。
    /// 失败时保留暂存数据。只有成功、用户跳过或移除任务时才清理。
    /// </summary>
    private async Task Run(Job job, Entry entry)
    {
        using var cancel = new CancellationTokenSource();
        rotation.Started(job);
        running.Add(entry.Id, cancel);
        var ct = cancel.Token;
        entry.State = Status.Running;
        entry.LoginSite = null;
        entry.Failure = FailureKind.Unknown;
        entry.Error = "";
        entry.Progress = new("正在准备");
        var progress = new Progress<Transfer>(p =>
        {
            // 进度消息异步投递。旧执行轮次结束后，其迟到的进度不能覆盖重试任务。
            if (running.GetValueOrDefault(entry.Id) == cancel && !cancel.IsCancellationRequested)
                entry.Progress = p;
        });
        Save();
        try
        {
            if (StorageError != null)
                throw new IOException(StorageError);
            var output = entry.Output;
            var work = temporary.DirectoryPath(entry);
            var staging = Path.Combine(work, "finished" + Path.GetExtension(output.Path));
            var journal = Path.Combine(work, "publication.json");
            var site = sites.Require(output.File.Site);
            var restart = entry.Restart;
            entry.Restart = false;
            await Task.Run(
                async () =>
                {
                    using var session = monitor?.Begin();
                    entry.Session = session;
                    if (File.Exists(output.Path))
                    {
                        if (await WasPublished(output.Path, staging, journal, ct))
                            return;
                        throw new IOException("目标文件已存在，请另存。");
                    }
                    temporary.Prepare(work);
                    await site.Download(
                        output with
                        {
                            Path = staging,
                        },
                        work,
                        restart,
                        progress,
                        ct
                    );
                    ct.ThrowIfCancellationRequested();
                    entry.Publishing = true;
                    if (!File.Exists(staging) || new FileInfo(staging).Length == 0)
                        throw new IOException("未生成有效文件。");
                    // 先记录经过校验的成品，再原子移动。重启后可确认已经发布的文件属于此任务。
                    LocalData.Atomic(journal, JsonSerializer.SerializeToUtf8Bytes(await Fingerprint(staging, ct)));
                    ct.ThrowIfCancellationRequested();
                    // 预检与实际发布之间可能有其他程序创建同名文件。拒绝覆盖，完整保留对方文件。
                    File.Move(staging, output.Path, false);
                },
                ct
            );
            var published = new FileInfo(output.Path);
            entry.Length = published.Length;
            entry.PublishedWriteUtc = published.LastWriteTimeUtc;
            entry.State = Status.Completed;
        }
        // 只将本次取消令牌引发的取消视为暂停。网络超时仍按失败处理，避免误报为用户暂停。
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            entry.State =
                entry.Progress?.Recovery == Recovery.Restart ? Status.Restart : Status.Paused;
            if (entry.State == Status.Restart)
                entry.Error = "当前文件需从头下载。";
        }
        catch (SitePauseRequired e)
        {
            foreach (var other in Jobs.SelectMany(j => j.Files).Where(f => f == entry ||
                f.State == Status.Waiting && f.Output.File.Site == entry.Output.File.Site))
            {
                other.State = Status.Paused;
                other.Failure = e.RequiresConfirmation ? FailureKind.SiteConfirmation : FailureKind.SiteLimit;
                other.Error = e.Message;
            }
        }
        catch (LoginRequired e)
        {
            entry.LoginSite = e.Site;
            entry.State = Status.Login;
            entry.Error = e.Message;
        }
        catch (RestartRequired e)
        {
            entry.State = Status.Restart;
            entry.Error = e.Message;
        }
        catch (Exception e)
        {
            entry.State = Status.Failed;
            entry.Failure = LocalData.Classify(e);
            entry.Error = LocalData.Reason(e);
        }
        finally
        {
            entry.Session = null;
            entry.Publishing = false;
            running.Remove(entry.Id);
            if (entry.State != Status.Paused) entry.BatchPaused = false;
            Finish(job);
            if (entry.State == Status.Completed)
                await Retire([entry]);
            else
                Save();
        }
    }
}
