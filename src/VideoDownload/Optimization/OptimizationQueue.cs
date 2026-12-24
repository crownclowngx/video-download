using System.Security.Cryptography;

namespace VideoDownload.Optimization;

public interface IOptimizationStore
{
    List<Batch> Read();
    void Save(List<Batch> batches);
}

/// <summary>命令在桌面线程串行执行。后台处理器只上报数值，发布与状态持久化仍由队列负责。</summary>
public sealed class OptimizationQueue
{
    private readonly IOptimizationStore store;
    private readonly List<Batch> batches = [];
    private readonly IClipStorage storage;
    private bool loaded;
    private CancellationTokenSource? active;
    private bool shutdown;
    public IClipProcessor Processor { get; }
    public IReadOnlyList<Batch> Batches => batches;
    public WorkItem? Current { get; private set; }
    public Reading? Progress { get; private set; }
    public string? Error { get; private set; }
    public event Action? Changed;
    public bool Idle => active == null;
    public IEnumerable<string> Reservations => batches.SelectMany(b => b.Files)
        .Where(f => f.State != ClipState.Finished).Select(f => f.Target);

    public OptimizationQueue(IClipProcessor processor, IOptimizationStore store, IClipStorage storage)
    {
        Processor = processor;
        this.store = store;
        this.storage = storage;
        Load();
    }

    private void Load()
    {
        try
        {
            var snapshot = store.Read();
            foreach (var file in snapshot.SelectMany(b => b.Files).Where(f => f.State == ClipState.Running))
                file.State = ClipState.Interrupted;
            batches.Clear();
            batches.AddRange(snapshot);
            storage.Reserve(Reservations);
            loaded = true;
            Error = null;
        }
        catch (Exception ex) { batches.Clear(); Error = "优化队列读取失败，原记录已保留 · " + ex.Message; }
    }

    private bool Save()
    {
        if (!loaded) return false;
        try { storage.Reserve(Reservations); store.Save(batches); Error = null; return true; }
        catch (Exception ex) { Error = "优化队列保存失败 · " + ex.Message; return false; }
    }

    public void ResumeStorage()
    {
        if (!loaded) Load(); else Save();
        Pump();
        Changed?.Invoke();
    }

    public IClipStorage Storage => storage;
    public string[] Occupied() => Reservations.Concat(storage.Downloads).ToArray();

    public void Add(Batch batch)
    {
        if (Error != null) throw new IOException(Error);
        if (!batch.Settings.Valid) throw new InvalidDataException("请核对优化参数。");
        if (batch.Files.Count == 0) throw new InvalidOperationException("没有可优化的视频。");
        var occupied = new HashSet<string>(Occupied().Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        foreach (var f in batch.Files)
        {
            storage.Check(f.Input.Source);
            storage.Check(f.Target);
            f.Input.Check();
            if (f.EstimatedBytes <= 0) f.EstimatedBytes = Capacity.Estimate(f.Input, batch.Settings, batch.EngineKey);
            if (Path.Exists(f.Target) || !occupied.Add(Path.GetFullPath(f.Target)))
                throw new IOException("成品路径已被占用，请重新核对。");
        }
        foreach (var volume in Volumes(batch.Files))
            Capacity.Check(volume.Available, volume.Required, volume.Root);
        batches.Add(batch);
        if (!Save()) { batches.Remove(batch); storage.Reserve(Reservations); throw new IOException(Error); }
        Changed?.Invoke();
        Pump();
    }

    public IEnumerable<(string Root, long Required, long Available)> Volumes(IEnumerable<WorkItem> plan)
    {
        var pending = batches.SelectMany(b => b.Files.Where(f => f.State is ClipState.Waiting or ClipState.Running)
            .Select(f => (f.Target, Size: Size(f, b))));
        foreach (var volume in plan.GroupBy(f => Path.GetPathRoot(f.Target)!, StringComparer.OrdinalIgnoreCase))
        {
            var sizes = pending.Where(f => SameRoot(volume.Key, f.Target)).Select(f => f.Size)
                .Concat(volume.Select(f => f.EstimatedBytes));
            yield return (volume.Key, Capacity.Peak(sizes), storage.Available(volume.Key));
        }
    }

    private static bool SameRoot(string root, string path) =>
        string.Equals(Path.GetPathRoot(path), root, StringComparison.OrdinalIgnoreCase);
    private static long Size(WorkItem file, Batch batch) => file.EstimatedBytes > 0
        ? file.EstimatedBytes : Capacity.Estimate(file.Input, batch.Settings, batch.EngineKey);

    private void CheckPaths(WorkItem file)
    {
        storage.Check(file.Input.Source);
        storage.Check(file.Target);
        if (storage.Downloads.Contains(Path.GetFullPath(file.Target), StringComparer.OrdinalIgnoreCase))
            throw new IOException("下载队列已占用目标路径。");
    }

    public void Retry(Batch batch)
    {
        var changed = batch.Files.Where(f => f.State is ClipState.Interrupted or ClipState.Failed)
            .Select(f => (File: f, f.State)).ToList();
        foreach (var (file, _) in changed) file.State = ClipState.Waiting;
        if (!Save()) foreach (var (file, state) in changed) file.State = state;
        Changed?.Invoke();
        Pump();
    }

    public void Prioritize(Batch batch)
    {
        var i = batches.IndexOf(batch);
        if (i <= 0) return;
        batches.RemoveAt(i);
        batches.Insert(0, batch);
        if (!Save()) { batches.RemoveAt(0); batches.Insert(i, batch); }
        Changed?.Invoke();
    }

    public void Remove(Batch batch)
    {
        if (Current != null && batch.Files.Contains(Current))
        {
            active?.Cancel();
            return;
        }
        var i = batches.IndexOf(batch);
        if (i < 0) return;
        batches.RemoveAt(i);
        if (!Save()) { batches.Insert(i, batch); storage.Reserve(Reservations); }
        Changed?.Invoke();
    }

    public void Shutdown()
    {
        shutdown = true;
        active?.Cancel();
    }

    public void Pump()
    {
        if (shutdown || !Idle || Error != null) return;
        // 已发布的成品仍可按摘要认领。缺少组件时，未处理的文件保留原配置，等待手动重试。
        if (batches.Any(b => b.Files.Any(f => f.State == ClipState.Waiting)) && !Processor.Installed)
        {
            var paused = false;
            foreach (var file in batches.SelectMany(b => b.Files).Where(f => f.State == ClipState.Waiting))
            {
                if (file.Digest != null && File.Exists(file.Target)) continue;
                file.State = ClipState.Interrupted;
                file.Failure = "未找到优化组件，请安装或选择原目录后重试。";
                paused = true;
            }
            if (paused)
            {
                Save();
                Changed?.Invoke();
                if (Error != null) return;
            }
        }
        foreach (var batch in batches)
        {
            var next = batch.Files.FirstOrDefault(x => x.State == ClipState.Waiting);
            if (next == null) continue;
            active = new();
            _ = Execute(batch, next, active);
            break;
        }
    }

    private static async Task<string> Hash(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }

    private async Task Execute(Batch batch, WorkItem file, CancellationTokenSource run)
    {
        var ct = run.Token;
        Current = file;
        Progress = new("准备中");
        file.State = ClipState.Running;
        file.Failure = null;
        Scratch? scratch = null;
        try
        {
            if (!Save()) { file.State = ClipState.Interrupted; return; }
            await Task.Yield();
            Changed?.Invoke();
            CheckPaths(file);
            if (File.Exists(file.Target))
            {
                if (file.Digest == null || await Hash(file.Target, ct) != file.Digest)
                    throw new IOException("成品路径已被其他文件占用。");
            }
            else
            {
                file.Input.Check();
                string root = Path.GetPathRoot(file.Target)!;
                Capacity.Check(storage.Available(root), Capacity.Peak([Size(file, batch)]), root);
                scratch = storage.Stage(file.Target);
                var staging = scratch.Path;
                var progress = new Progress<Reading>(p => { if (active == run) Progress = p; });
                await Processor.Process(file.Input, batch.Settings, batch.EngineKey, staging, progress, ct);
                CheckPaths(file);
                file.Digest = await Hash(staging, ct);
                file.Input.Check();
                ct.ThrowIfCancellationRequested();
                if (!Save()) { file.State = ClipState.Interrupted; return; }
                CheckPaths(file);
                File.Move(staging, file.Target);
            }
            file.State = ClipState.Finished;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            file.State = ClipState.Interrupted;
            if (!shutdown)
                foreach (var other in batch.Files.Where(f => f.State == ClipState.Waiting))
                    other.State = ClipState.Interrupted;
        }
        catch (Exception ex) when (ex is EnvironmentFailure or UnauthorizedAccessException ||
            ex is IOException && (ex.HResult & 0xffff) is 39 or 112)
        {
            file.State = ClipState.Failed;
            file.Failure = ex is EnvironmentFailure ? ex.Message : "请检查写入权限和磁盘空间。";
            foreach (var waiting in batches.SelectMany(b => b.Files).Where(f => f.State == ClipState.Waiting))
            {
                waiting.State = ClipState.Interrupted;
                waiting.Failure = "环境异常已暂停 · " + file.Failure;
            }
        }
        catch (Exception ex)
        {
            file.State = ClipState.Failed;
            file.Failure = ex is IOException or InvalidOperationException or InvalidDataException
                ? ex.Message : "处理失败，请核对视频和工具配置。";
        }
        finally
        {
            scratch?.Dispose();
            if (Error == null) Save();
            active = null;
            Current = null;
            Progress = null;
            run.Dispose();
            Changed?.Invoke();
            Pump();
        }
    }
}
