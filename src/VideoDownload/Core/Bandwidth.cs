namespace VideoDownload.Core;

/// <summary>全局响应流按主机排队。重定向、退避和本地媒体处理都在租约外执行。</summary>
public sealed class Bandwidth
{
    private readonly object sync = new();
    private readonly Dictionary<string, int> hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Waiter> waiting = [];
    private int active;
    private int capacity = 4;

    private sealed record Waiter(string Host, TaskCompletionSource<IDisposable> Ready);
    private sealed class Lease(Bandwidth owner, string host) : IDisposable
    {
        private int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                owner.Release(host);
        }
    }

    public void Configure(int parallel, int limit)
    {
        MiB = limit;
        lock (sync)
        {
            capacity = Math.Max(4, parallel);
            Dispatch();
        }
    }

    public async Task<IDisposable> Acquire(string host, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var item = new Waiter(host, new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (sync)
        {
            waiting.Add(item);
            Dispatch();
        }
        using var registration = ct.Register(() =>
        {
            lock (sync)
                if (waiting.Remove(item))
                    item.Ready.TrySetCanceled(ct);
        });
        return await item.Ready.Task;
    }

    private void Release(string host)
    {
        lock (sync)
        {
            active--;
            if (--hosts[host] == 0)
                hosts.Remove(host);
            Dispatch();
        }
    }

    private void Dispatch()
    {
        while (active < capacity)
        {
            var index = waiting.FindIndex(item => hosts.GetValueOrDefault(item.Host) < 2);
            if (index < 0)
                return;
            var next = waiting[index];
            waiting.RemoveAt(index);
            active++;
            hosts[next.Host] = hosts.GetValueOrDefault(next.Host) + 1;
            next.Ready.SetResult(new Lease(this, next.Host));
        }
    }

    private readonly SemaphoreSlim gate = new(1, 1);
    private long due;
    private int limit;
    public int MiB
    {
        get => Volatile.Read(ref limit);
        set => Volatile.Write(ref limit, Math.Max(0, value));
    }

    // 短读按实际字节计费，使用绝对截止时间吸收定时器误差。空闲后最多补发 50 ms。
    public async Task Wait(int bytes, CancellationToken ct)
    {
        if (MiB == 0)
            return;
        await gate.WaitAsync(ct);
        try
        {
            var speed = MiB;
            if (speed == 0)
                return;
            var now = Stopwatch.GetTimestamp();
            due = Math.Max(due, now - Stopwatch.Frequency / 20)
                + (long)(bytes / (1048576d * speed) * Stopwatch.Frequency);
            while (MiB > 0)
            {
                var delay = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due);
                if (delay.TotalMilliseconds < 1)
                    break;
                await Task.Delay(delay, ct);
            }
        }
        finally
        {
            gate.Release();
        }
    }
}
