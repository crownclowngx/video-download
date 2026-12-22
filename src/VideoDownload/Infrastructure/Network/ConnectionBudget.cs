namespace VideoDownload.Infrastructure.Network;

/// <summary>全局响应流按主机排队。重定向、退避和本地媒体处理都在租约外执行。</summary>
internal sealed class ConnectionBudget(int capacity, int perHost)
{
    private readonly object sync = new();
    private readonly Dictionary<string, int> hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Waiter> waiting = [];
    private int active;

    private sealed record Waiter(string Host, TaskCompletionSource<IDisposable> Ready);
    private sealed class Lease(ConnectionBudget owner, string host) : IDisposable
    {
        private int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                owner.Release(host);
        }
    }

    public void Configure(int parallel, int hostLimit)
    {
        lock (sync)
        {
            capacity = parallel;
            perHost = hostLimit;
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
            var index = waiting.FindIndex(item => hosts.GetValueOrDefault(item.Host) < perHost);
            if (index < 0)
                return;
            var next = waiting[index];
            waiting.RemoveAt(index);
            active++;
            hosts[next.Host] = hosts.GetValueOrDefault(next.Host) + 1;
            next.Ready.SetResult(new Lease(this, next.Host));
        }
    }
}
