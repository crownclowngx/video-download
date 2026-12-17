using System.Security.Cryptography;

namespace VideoDownload.Core;

/// <summary>
/// 队列拥有调度与文件状态，站点拥有实际下载步骤。所有状态迁移在调用方的 UI 上下文串行完成。
/// 不同任务可并发，同一任务每次只执行一个文件，避免同一断点被多个执行实例同时写入。
/// </summary>
public sealed class DownloadQueue(Sites sites, Workspace workspace, Bandwidth bandwidth)
{
    private readonly Dictionary<Guid, CancellationTokenSource> running = [];
    private bool closing;
    public bool Idle => running.Count == 0;
    public string? StorageError { get; private set; }
    public event Action? Changed;
    public List<Job> Jobs => workspace.Data.Jobs;

    /// <summary>
    /// 状态保存失败时阻止新任务启动。现有临时文件保留，等待存储恢复。
    /// </summary>
    public void Save()
    {
        try
        {
            workspace.Save();
            StorageError = null;
        }
        catch (Exception e)
        {
            StorageError = "任务保存失败 · " + LocalData.Reason(e);
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// 在启动或队列变化后调度。Run 在第一次异步等待之前登记占用，重复调度不会启动相同任务。
    /// </summary>
    public void Pump()
    {
        bandwidth.MiB = workspace.Data.Limit;
        foreach (
            var job in Jobs.Where(j => j.Finished == null && !running.ContainsKey(j.Id)).ToList()
        )
        {
            if (closing || StorageError != null || running.Count >= workspace.Data.Parallel)
                break;
            var file = job.Files.FirstOrDefault(f => f.State == Status.Waiting);
            if (file != null)
                _ = Run(job, file);
        }
    }

    /// <summary>
    /// 手动暂停和批量暂停分别记录。批量操作不得隐式丢弃不可续传的文件或打断正在发布的成品。
    /// </summary>
    public void Pause(Job job, bool batch = false)
    {
        if (job.Active?.Progress?.Recovery is Recovery.Restart or Recovery.Step && batch)
            return;
        job.BatchPaused = batch;
        foreach (var entry in job.Files.Where(t => t.State == Status.Waiting))
            entry.State = Status.Paused;
        if (running.TryGetValue(job.Id, out var cts))
        {
            cts.Cancel();
        }
        Save();
    }

    /// <summary>
    /// 只改变用户选定状态的文件。例如补下失败项时，不能顺带启动手动暂停项。
    /// </summary>
    public void Resume(Job job, Status state)
    {
        job.BatchPaused = false;
        foreach (var entry in job.Files.Where(f => f.State == state))
        {
            entry.Restart = state == Status.Restart;
            entry.State = Status.Waiting;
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
        foreach (var pair in running)
            pair.Value.Cancel();
        Save();
    }

    public void Skip(Job job, Entry file)
    {
        if (file.Done || file.State == Status.Running)
            return;
        file.State = Status.Skipped;
        Clean(file);
        Finish(job);
        Save();
    }

    public void Remove(Job job)
    {
        if (running.ContainsKey(job.Id))
            return;
        Jobs.Remove(job);
        foreach (var file in job.Files)
            Clean(file);
        Save();
    }

    /// <summary>
    /// 每个文件独享目标目录下的暂存子目录，跨盘保存时依然可以在同一卷内发布文件。
    /// </summary>
    private static string Work(Entry file) =>
        Path.Combine(Path.GetDirectoryName(file.Output.Path)!, ".shiliu-" + file.Id.ToString("N"));

    /// <summary>发布前记录已校验成品的长度与摘要，供进程在移动文件后、保存队列前中断时恢复。</summary>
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

    private static void Clean(Entry file)
    {
        try
        {
            var work = Work(file);
            if (!Directory.Exists(work))
                return;
            foreach (var name in Directory.EnumerateFiles(work))
                File.Delete(name);
            Directory.Delete(work);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void Finish(Job job)
    {
        if (job.Files.All(f => f.Done))
            job.Finished = DateTime.Now;
    }

    /// <summary>
    /// 单个文件的完整生命周期。下载、校验、合并放到后台，回到原上下文更新队列并持久化。
    /// 失败时保留暂存数据。只有成功、用户跳过或移除任务时才清理。
    /// </summary>
    private async Task Run(Job job, Entry entry)
    {
        using var cancel = new CancellationTokenSource();
        running.Add(job.Id, cancel);
        var ct = cancel.Token;
        entry.State = Status.Running;
        entry.LoginSite = null;
        entry.Error = "";
        entry.Progress = new("正在准备");
        var progress = new Progress<Transfer>(p =>
        {
            // 进度消息异步投递。旧执行轮次结束后，其迟到的进度不能覆盖重试任务。
            if (running.GetValueOrDefault(job.Id) == cancel && !cancel.IsCancellationRequested)
                entry.Progress = p;
        });
        Save();
        try
        {
            if (StorageError != null)
                throw new IOException(StorageError);
            var output = entry.Output;
            var work = Work(entry);
            var staging = Path.Combine(work, "finished" + Path.GetExtension(output.Path));
            var journal = Path.Combine(work, "publication.json");
            var site = sites.All[output.File.Site];
            var restart = entry.Restart;
            entry.Restart = false;
            await Task.Run(
                async () =>
                {
                    if (File.Exists(output.Path))
                    {
                        if (await WasPublished(output.Path, staging, journal, ct))
                            return;
                        throw new IOException("目标文件已存在，请另存。");
                    }
                    Directory.CreateDirectory(work);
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
            entry.Length = new FileInfo(output.Path).Length;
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
            entry.Error = LocalData.Reason(e);
        }
        finally
        {
            running.Remove(job.Id);
            Finish(job);
            Save();
            if (entry.State == Status.Completed && StorageError == null)
                Clean(entry);
        }
    }
}
