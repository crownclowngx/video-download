namespace VideoDownload.Providers.Bilibili;

public sealed partial class BiliApi
{
    private readonly object catalogLock = new();
    private int catalogVersion;
    private readonly Dictionary<string, Pending> pending = [];
    private readonly Dictionary<string, Cached> cache = [];
    private sealed record Cached(JsonObject Data, long Created)
    {
        public long Used { get; set; } = Created;
    }

    private sealed class Pending
    {
        public readonly CancellationTokenSource Cancellation = new();
        public Task<JsonObject> Task { get; }
        public Pending(BiliApi api, string path, Uri? source) =>
            Task = api.Get(path, Cancellation.Token, source);
        public int Waiters;
    }

    // 作品详情短时复用。目录页仅合并在途请求，换号或重放时仍从首页获取最新分页。
    internal async Task<JsonObject> CatalogData(string path, CancellationToken ct,
        Uri? source = null, bool cacheResult = false)
    {
        ct.ThrowIfCancellationRequested();
        Pending current;
        int version;
        lock (catalogLock)
        {
            version = catalogVersion;
            if (cacheResult && cache.TryGetValue(path, out var hit)
                && Stopwatch.GetElapsedTime(hit.Created) < Policy.CacheLifetime)
            {
                hit.Used = Stopwatch.GetTimestamp();
                return hit.Data.DeepClone().AsObject();
            }
            if (!Policy.MergeCatalogRequests || !pending.TryGetValue(path, out current!))
            {
                current = new Pending(this, path, source);
                if (Policy.MergeCatalogRequests)
                    pending.Add(path, current);
            }
            current.Waiters++;
        }

        try
        {
            var data = await current.Task.WaitAsync(ct);
            lock (catalogLock)
            {
                ct.ThrowIfCancellationRequested();
                if (version != catalogVersion)
                    throw new InvalidOperationException("账号已变化，请重新加载目录。");
                if (cacheResult && Policy.CacheCapacity > 0
                    && data.N("aid") > 0 && data["pages"] is JsonArray { Count: > 0 })
                {
                    if (cache.Count >= Policy.CacheCapacity && !cache.ContainsKey(path))
                        cache.Remove(cache.MinBy(pair => pair.Value.Used).Key);
                    cache[path] = new(data, Stopwatch.GetTimestamp());
                }
                return data.DeepClone().AsObject();
            }
        }
        finally
        {
            bool last;
            lock (catalogLock)
            {
                last = --current.Waiters == 0;
                if (last && pending.GetValueOrDefault(path) == current)
                    pending.Remove(path);
            }
            if (last)
            {
                if (!current.Task.IsCompleted)
                    current.Cancellation.Cancel();
                current.Cancellation.Dispose();
            }
        }
    }
}
