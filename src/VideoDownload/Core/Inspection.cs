namespace VideoDownload.Core;

internal static class Inspection
{
    // 由调用上下文启动固定数量的异步循环，避免为大列表一次创建数千个等待任务。
    public static Task Run(Sites sites, string site, int limit, int count, Func<int, Task> inspect, CancellationToken ct)
    {
        int next = -1;
        int workers = sites.All.GetValueOrDefault(site)?.SupportsParallelInspection == true
            ? Math.Clamp(limit, 1, 6) : 1;
        async Task Worker()
        {
            int index;
            while ((index = Interlocked.Increment(ref next)) < count)
            {
                ct.ThrowIfCancellationRequested();
                await inspect(index);
            }
        }
        return Task.WhenAll(Enumerable.Range(0, Math.Min(workers, count)).Select(_ => Worker()));
    }
}

/// <summary>仅对声明资源键稳定的来源跨目录查重。旧任务缺少时间戳时仍要求长度一致。</summary>
internal sealed class OutputHistory(Settings settings, Sites sites)
{
    internal enum MatchKind { None, Saved, Queued }
    private readonly ILookup<ResourceRef, Entry> files = settings.Jobs.SelectMany(j => j.Files)
        .Where(e => e.State != Status.Skipped).ToLookup(e => e.Output.File);

    public MatchKind Match(Output output)
    {
        if (sites.All.GetValueOrDefault(output.File.Site)?.StableOutputs != true) return MatchKind.None;
        foreach (var e in files[output.File])
        {
            if (e.Output.Options != output.Options || e.Output.OptionScope != output.OptionScope
                || !string.Equals(Path.GetExtension(e.Output.Path), Path.GetExtension(output.Path),
                    StringComparison.OrdinalIgnoreCase)) continue;
            if (!e.Done) return MatchKind.Queued;
            if (!settings.SkipDownloaded || e.Length <= 0) continue;
            try
            {
                var file = new FileInfo(e.Output.Path);
                if (file.Exists && file.Length == e.Length
                    && (e.PublishedWriteUtc == null || e.PublishedWriteUtc == file.LastWriteTimeUtc)) return MatchKind.Saved;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return MatchKind.None;
    }
}
