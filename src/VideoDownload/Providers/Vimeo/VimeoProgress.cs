namespace VideoDownload.Providers.Vimeo;

// 每个文件独立采样。网络流量包括重试，文件进度只保留有效字节，复核本地文件不产生流量。
internal sealed class VimeoProgress(IProgress<Transfer> progress)
{
    private readonly Lock gate = new();
    private readonly Stopwatch clock = new();
    private readonly Queue<(double Time, long Bytes)> samples = new();
    private readonly HashSet<string> verified = [];
    private string? version;
    private int count;
    private long? total;
    private long traffic, saved, pending;

    // 刷新前已等待所有并发读写及采样结束。同版本重新复核时按本地分片名去重。
    public Timer Begin(Manifest plan, string currentVersion)
    {
        if (version != currentVersion)
        {
            verified.Clear();
            saved = 0;
            version = currentVersion;
        }
        (count, total) = plan.TransferSize();
        pending = traffic = 0;
        samples.Clear();
        samples.Enqueue((0, 0));
        clock.Restart();
        Report(0);
        return new Timer(_ => Sample(), null, 250, 250);
    }

    public void Read(int bytes)
    {
        lock (gate)
        {
            traffic += bytes;
            pending += bytes;
        }
    }

    public void Discard(long bytes)
    {
        lock (gate) pending -= bytes;
    }

    public void Complete(string name, long length, long downloaded)
    {
        lock (gate)
        {
            pending -= downloaded;
            if (verified.Add(name)) saved += length;
            if (verified.Count == 1 || verified.Count == count) Sample();
        }
    }

    private void Sample()
    {
        lock (gate)
        {
            var now = clock.Elapsed.TotalSeconds;
            while (samples.Count > 1 && now - samples.Peek().Time > 5)
                samples.Dequeue();
            var first = samples.Peek();
            var elapsed = now - first.Time;
            Report(elapsed < .25 ? 0 : (traffic - first.Bytes) / elapsed);
            if (elapsed >= .25) samples.Enqueue((now, traffic));
        }
    }

    private void Report(double speed)
    {
        var stage = $"分片 {verified.Count}/{count}";
        if (total == null) stage += $" · {(double)verified.Count / count:P1}";
        progress.Report(new(stage, saved + pending, total, Recovery.Segment, speed));
    }

    public void Refresh() => progress.Report(new("正在刷新点播地址", saved, total, Recovery.Segment));
    public long Saved => saved;
}
