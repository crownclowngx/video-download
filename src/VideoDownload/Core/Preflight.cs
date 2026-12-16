namespace VideoDownload.Core;

/// <summary>
/// 一次提交前的核对结果。Ready 是可执行清单，Problems 供用户决定返回修改还是先提交可用部分。
/// 登录和重名处理均由调用方确认。预检本身不加入队列，也不修改用户勾选。
/// </summary>
public sealed class Preflight
{
    public List<(Node Node, Output Output)> Ready { get; } = [];
    public List<string> Problems { get; } = [];
    public HashSet<string> LoginSites { get; } = [];
    public List<string> Renamed { get; } = [];

    public static async Task<Preflight> Check(
        Selection selection,
        string directory,
        Sites sites,
        Workspace workspace,
        CancellationToken token
    )
    {
        var result = new Preflight();
        var planned = selection.Plan(directory);
        // reserved 处理同一批次内的路径碰撞。已有任务和磁盘文件由工作区独立检查。
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var existing = workspace
            .Data.Jobs.Where(j => j.Finished == null)
            .SelectMany(j => j.Files)
            .Where(e => !e.Done)
            .Select(e => e.Output)
            .ToHashSet();
        long bytes = 0;
        foreach (var (node, output) in planned)
        {
            token.ThrowIfCancellationRequested();
            // 逐文件询问对应站点。同一父节点下的附件和正文可以有不同身份要求。
            var file = output.File;
            var name = Path.GetFileName(output.Path);
            if (existing.Contains(output))
            {
                result.Problems.Add(name + " · 已在队列中");
                continue;
            }
            Availability availability;
            try
            {
                availability = await sites.All[file.Site].Inspect(file, output.Options, token);
            }
            catch (LoginRequired e)
            {
                availability = new(Access.Required, e.Message);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                availability = new(Access.Unknown, LocalData.Reason(e));
            }
            if (availability.Access is Access.Required or Access.Denied or Access.Unknown)
            {
                if (availability.Access == Access.Required)
                    result.LoginSites.Add(file.Site);
                result.Problems.Add(name + " · " + availability.Message);
                continue;
            }
            bytes += availability.Bytes ?? 0;
            var target = output;
            int index = 1;
            while (workspace.Conflict(target) != null || !reserved.Add(target.Path))
            {
                var path = Path.Combine(
                    Path.GetDirectoryName(output.Path)!,
                    Path.GetFileNameWithoutExtension(output.Path)
                        + $" ({++index})"
                        + Path.GetExtension(output.Path)
                );
                target = output with { Path = path };
            }
            if (target != output)
                result.Renamed.Add(target.Path);
            result.Ready.Add((node, target));
        }
        token.ThrowIfCancellationRequested();
        // 合并时原始轨道和成品会短时间同时存在，按已知体积预留两份空间。
        if (result.Ready.Count > 0)
            Workspace.CheckDirectory(directory, bytes * 2);
        return result;
    }
}
