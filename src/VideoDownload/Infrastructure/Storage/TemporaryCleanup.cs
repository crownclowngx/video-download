namespace VideoDownload.Infrastructure.Storage;

/// <summary>在队列上下文维护清单和占用，仅将目录 I/O 交给后台。</summary>
public sealed class TemporaryCleanup(Workspace workspace) : ITemporaryStorage
{
    private readonly HashSet<TemporaryOutput> cleaning = [];
    public bool Busy => cleaning.Count != 0;

    public string DirectoryPath(Entry file) => TemporaryDirectory.PathFor(TemporaryOutput.For(file));
    public void Prepare(string path) => TemporaryDirectory.Prepare(path);

    // 预览和实际清理都按最新状态过滤，旧的确认清单不能授权删除正在使用的目录。
    public TemporaryOutput[] PendingCleanup
    {
        get
        {
            var retained = workspace.Data.Jobs.Where(job => job.Finished == null).SelectMany(job => job.Files)
                .Where(file => !file.Done).Select(file => file.Id).ToHashSet();
            return workspace.Data.PendingCleanup.Where(record =>
                !cleaning.Contains(record) && !retained.Contains(record.Id)).ToArray();
        }
    }

    public async Task<(long Bytes, List<string> Errors)> Cleanup(IEnumerable<TemporaryOutput> records, bool delete)
    {
        long bytes = 0;
        var errors = new List<string>();
        var pending = workspace.Data.PendingCleanup;
        var batch = records.Intersect(PendingCleanup).ToArray();
        if (delete && workspace.StorageError != null)
            return (0, [workspace.StorageError]);

        cleaning.UnionWith(batch);
        var changed = false;
        try
        {
            foreach (var record in batch)
            {
                try
                {
                    bytes += await Task.Run(() => TemporaryDirectory.Inspect(record, delete));
                    if (delete)
                        changed |= pending.Remove(record);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    errors.Add(Path.GetFileName(record.Target) + " · " + LocalData.Reason(e));
                }
            }
        }
        finally
        {
            cleaning.ExceptWith(batch);
            if (changed && !workspace.TrySave())
                errors.Add(workspace.StorageError!);
        }
        return (bytes, errors);
    }
}
