namespace VideoDownload.Infrastructure.Network;

/// <summary>全局响应流按主机排队。重定向、退避和本地媒体处理都在租约外执行。</summary>
internal sealed class ConnectionBudget(int capacity, int perHost)
{
    private readonly object sync = new();
    private readonly Dictionary<string, int> hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Waiter> waiting = [];
    private int active;

    private sealed record Waiter(string Host, Bandwidth.Session? Session, TaskCompletionSource<IDisposable> Ready);
    private sealed class Lease(ConnectionBudget owner, Waiter waiter) : IDisposable
    {
        private int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                owner.Release(waiter);
        }
    }

    public void Configure(int maxConnections, int hostLimit)
    {
        lock (sync)
        {
            capacity = maxConnections;
            perHost = hostLimit;
            Dispatch();
        }
    }

    public async Task<IDisposable> Acquire(string host, CancellationToken ct, Bandwidth.Session? session = null)
    {
        ct.ThrowIfCancellationRequested();
        var item = new Waiter(host, session, new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (sync)
        {
            session?.Change(pending: 1, granted: 0);
            waiting.Add(item);
            Dispatch();
        }
        using var registration = ct.Register(() =>
        {
            lock (sync)
                if (waiting.Remove(item))
                {
                    session?.Change(pending: -1, granted: 0);
                    item.Ready.TrySetCanceled(ct);
                }
        });
        return await item.Ready.Task;
    }

    private void Release(Waiter waiter)
    {
        lock (sync)
        {
            var host = waiter.Host;
            waiter.Session?.Change(pending: 0, granted: -1);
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
            next.Session?.Change(pending: -1, granted: 1);
            next.Ready.SetResult(new Lease(this, next));
        }
    }
}
