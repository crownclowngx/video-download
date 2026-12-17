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
    public List<string> ChangedPaths { get; } = [];
    public long KnownBytes { get; private set; }
    public int UnknownSizes { get; private set; }
    public bool Estimated { get; private set; }

    // 输出记录还带有文案、计数、临时候选等无关信息，不能直接依赖记录相等性。
    private readonly record struct Identity(string Site, string Key, Options Options, string Path)
    {
        public static Identity For(Output output)
        {
            var file = output.File;
            // Selection.For 已在生成清单时去除了无关选项，队列保存同一份有效规格。
            var path = System.IO.Path.GetFullPath(output.Path);
            return new(
                file.Site,
                file.Key,
                output.Options,
                OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path
            );
        }
    }

    public static async Task<Preflight> Check(
        Selection selection,
        string directory,
        Sites sites,
        Workspace workspace,
        CancellationToken token
    )
    {
        var result = new Preflight();
        var flags = selection.Effective();
        if (selection.Nodes.Any(n => flags[n.Id] && selection.NeedsLoad(n)))
        {
            result.Problems.Add("请先核对所选目录和附件。");
            return result;
        }
        var planned = selection.Plan(directory);
        // reserved 处理同一批次内的路径碰撞。已有任务和磁盘文件由工作区独立检查。
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var existing = workspace
            .Data.Jobs.Where(j => j.Finished == null)
            .SelectMany(j => j.Files)
            .Where(e => !e.Done)
            .Select(e => Identity.For(e.Output))
            .ToHashSet();
        foreach (var (node, output) in planned)
        {
            token.ThrowIfCancellationRequested();
            // 逐文件询问对应站点。同一父节点下的附件和正文可以有不同身份要求。
            var file = output.File;
            var name = Path.GetFileName(output.Path);
            if (file.Profile is { } profile && !profile.Supports(output.Options))
            {
                result.Problems.Add(name + " · 所选规格已不可用，请调整。");
                continue;
            }
            var provider = file.Site;
            Availability availability;
            try
            {
                availability = await sites.All[file.Site].Inspect(file, output.Options, token);
            }
            catch (LoginRequired e)
            {
                provider = e.Site ?? file.Site;
                availability = new(Access.Required, e.Message);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                availability = new(Access.Unknown, LocalData.Reason(e));
            }
            if (availability.Access is Access.Required or Access.Denied or Access.Unknown)
            {
                if (availability.Access == Access.Required)
                    result.LoginSites.Add(provider);
                result.Problems.Add(name + " · " + availability.Message);
                continue;
            }
            var ext = availability.Extension ?? file.Profile?.Choice(output.Options)?.Extension ?? file.Extension;
            if (!OutputProfile.ValidExtension(ext))
            {
                result.Problems.Add(name + " · 输出后缀无效");
                continue;
            }
            var target = output;
            if (Path.GetExtension(output.Path) != "." + ext)
            {
                selection.ConfirmExtension(file, output.Options, ext);
                result.ChangedPaths.Add(name + " → " + Path.GetFileName(Path.ChangeExtension(output.Path, ext)));
                continue;
            }
            if (!existing.Add(Identity.For(target)))
            {
                result.Problems.Add(name + " · 已在队列或本次提交中");
                continue;
            }
            if (availability.Bytes is >= 0 and var bytes)
                result.KnownBytes = Math.Min(long.MaxValue - bytes, result.KnownBytes) + bytes;
            else
                result.UnknownSizes++;
            result.Estimated |= availability.Estimated;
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
            Workspace.CheckDirectory(directory, Math.Min(result.KnownBytes, long.MaxValue / 2) * 2);
        return result;
    }
}
