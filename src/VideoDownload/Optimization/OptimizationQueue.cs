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
    private readonly List<Batch> batches;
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

    public OptimizationQueue(IClipProcessor processor, IOptimizationStore store)
    {
        Processor = processor;
        this.store = store;
        batches = store.Read();
        foreach (var file in batches.SelectMany(b => b.Files).Where(f => f.State == ClipState.Running))
            file.State = ClipState.Interrupted;
    }

    private bool Save()
    {
        try { store.Save(batches); Error = null; return true; }
        catch (Exception ex) { Error = "优化队列保存失败 · " + ex.Message; return false; }
    }

    public void ResumeStorage()
    {
        if (Save()) Pump();
        Changed?.Invoke();
    }

    public void Add(Batch batch)
    {
        if (batch.Files.Count == 0) throw new InvalidOperationException("没有可优化的视频。");
        var occupied = new HashSet<string>(Reservations, StringComparer.OrdinalIgnoreCase);
        foreach (var f in batch.Files)
        {
            f.Input.Check();
            if (Path.Exists(f.Target) || !occupied.Add(f.Target))
                throw new IOException("成品路径已被占用，请重新核对。");
        }
        batches.Add(batch);
        if (!Save()) { batches.Remove(batch); throw new IOException(Error); }
        Changed?.Invoke();
        Pump();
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
        if (!Save()) batches.Insert(i, batch);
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
        string? staging = null;
        try
        {
            if (!Save()) { file.State = ClipState.Interrupted; return; }
            await Task.Yield();
            Changed?.Invoke();
            if (File.Exists(file.Target))
            {
                if (file.Digest == null || await Hash(file.Target, ct) != file.Digest)
                    throw new IOException("成品路径已被其他文件占用。");
            }
            else
            {
                file.Input.Check();
                if (await Processor.Fingerprint(batch.Settings, ct) != batch.EngineKey)
                    throw new InvalidOperationException("工具、设备或模型已变化，请恢复原配置或重新创建任务。");
                var dir = Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
                staging = Path.Combine(dir.FullName, $".shiliu-{Guid.NewGuid():N}.part.mp4");
                var progress = new Progress<Reading>(p => { if (active == run) Progress = p; });
                await Processor.Process(file.Input, batch.Settings, staging, progress, ct);
                file.Digest = await Hash(staging, ct);
                file.Input.Check();
                ct.ThrowIfCancellationRequested();
                if (!Save()) { file.State = ClipState.Interrupted; return; }
                File.Move(staging, file.Target);
                staging = null;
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
        catch (Exception ex)
        {
            file.State = ClipState.Failed;
            file.Failure = ex is IOException or InvalidOperationException or InvalidDataException
                ? ex.Message : "处理失败，请核对视频和工具配置。";
        }
        finally
        {
            if (staging != null)
                try { File.Delete(staging); } catch (IOException) { } catch (UnauthorizedAccessException) { }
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
