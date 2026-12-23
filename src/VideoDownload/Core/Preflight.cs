namespace VideoDownload.Core;

/// <summary>
/// 一次提交前的核对结果。Ready 是可执行清单，Problems 供用户决定返回修改还是先提交可用部分。
/// 登录和重名处理均由调用方确认。预检本身不加入队列，也不修改用户勾选。
/// </summary>
public sealed class Preflight
{
    private readonly List<(Node Node, Output Output)> ready = [];
    public IReadOnlyList<(Node Node, Output Output)> Ready => ready.AsReadOnly();
    private readonly List<(Output Output, OutputHistory.MatchKind Kind)> matches = [];
    internal bool MatchesCurrentHistory(OutputHistory history) =>
        matches.All(item => history.Match(item.Output) == item.Kind);

    private Selection? owner;
    private string? destination;
    private int revision;
    private List<(Node Node, Output Output)> plan = [];

    // 比较原始计划。ready 中的路径可能是用户确认过的另存结果，不能重新生成覆盖。
    internal bool IsCurrent(Selection selection, string directory) =>
        owner == selection && destination == directory && revision == selection.Revision
        && ready.Count > 0 && ChangedPaths.Count == 0 && plan.SequenceEqual(selection.Plan(directory));
    public record SpecChange(Node Node, Options Requested, Options Proposed,
        string? PreviousExtension, string CurrentExtension);
    public List<SpecChange> Changes { get; } = [];
    public List<string> Problems { get; } = [];
    public HashSet<string> LoginSites { get; } = [];
    public List<string> Renamed { get; } = [];
    public List<string> ChangedPaths { get; } = [];
    public long KnownBytes { get; private set; }
    public long TemporaryBytes { get; private set; }
    public long RequiredBytes => AddBytes(KnownBytes, TemporaryBytes);
    private static long AddBytes(long total, long bytes) => total + Math.Clamp(bytes, 0, long.MaxValue - total);

    public int Downloaded { get; private set; }
    public int Queued { get; private set; }
    public int UnknownSizes { get; private set; }
    public bool Estimated { get; private set; }

    // 任务身份使用稳定引用、有效规格与规范化路径。
    private readonly record struct Identity(ResourceRef File, Options Options, string? Scope, string Path)
    {
        public static Identity For(Output output)
        {
            var file = output.File;
            // Selection.For 已在生成清单时去除了无关选项，队列保存同一份有效规格。
            var path = System.IO.Path.GetFullPath(output.Path);
            return new(
                file,
                output.Options,
                output.OptionScope,
                OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path
            );
        }
    }

    public static async Task<Preflight> Check(
        Selection selection,
        string directory,
        Sites sites,
        IOutputContext workspace,
        CancellationToken token,
        Action<int, int, string>? progress = null
    )
    {
        var result = new Preflight { revision = selection.Revision };
        result.Problems.AddRange(selection.SelectionIssues());
        // 加载失败只隔离该加载器返回的内容。保留问题提示，由用户明确确认部分提交。
        var stale = new HashSet<Node>();
        foreach (var branch in selection.PendingResolution())
        {
            if (stale.Contains(branch))
                continue;
            if (branch.State != LoadState.Failed || branch.Issue is not { } issue)
            {
                result.Problems.Add("请先核对所选目录和附件。");
                return result;
            }
            stale.UnionWith(branch.LoadedNodes);
            if (issue.RequiresLogin)
                result.LoginSites.Add(issue.Site ?? selection.Catalog.Site);
            result.Problems.Add(branch.Title + (branch.RefreshPending
                ? " · 账号变化后刷新失败，需重新核对。" : " · 目录加载失败，请重试或跳过该分支。") + issue.Message);
        }
        var planned = selection.Plan(directory);
        // reserved 处理同一批次内的路径碰撞。已有任务和磁盘文件由工作区独立检查。
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var existing = workspace
            .Jobs.Where(j => j.Finished == null)
            .SelectMany(j => j.Files)
            .Where(e => !e.Done)
            .Select(e => Identity.For(e.Output))
            .ToHashSet();
        var history = new OutputHistory(workspace, sites);
        var skipped = new OutputHistory.MatchKind[planned.Count];
        var results = new Availability?[planned.Count];
        var finished = new bool[planned.Count];
        // 仅同一处理方的连续清单共用核对槽。按实际完成数报告进度，按原序应用核对结果。
        for (int start = 0; start < planned.Count;)
        {
            int first = start;
            var site = planned[first].Output.File.Site;
            do { start++; } while (start < planned.Count && planned[start].Output.File.Site == site);
            int done = first, pending = first;
            progress?.Invoke(done, planned.Count, planned[first].Node.Title);
            await Inspection.Run(sites, site, workspace.InspectionParallel, start - first, async offset =>
            {
                int i = first + offset;
                var (node, output) = planned[i];
                if (!stale.Contains(node)
                    && node.File!.Profile?.Supports(output.Options) != false && selection.ChangedIntent(node, output) == null)
                {
                    skipped[i] = history.Match(output);
                    if (skipped[i] == OutputHistory.MatchKind.None)
                        results[i] = node.File.InspectOnDownload && sites.All.ContainsKey(site)
                            ? new Availability(Extension: node.File.Profile?.Choice(output.Options)?.Extension
                                ?? node.File.Extension)
                            : await sites.Inspect(node.File, output.Options, token);
                }
                lock (finished)
                {
                    finished[i] = true;
                    while (pending < start && finished[pending]) pending++;
                    done++;
                    if (pending < start) progress?.Invoke(done, planned.Count, planned[pending].Node.Title);
                }
            }, token);
        }
        for (int i = 0; i < planned.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var (node, output) = planned[i];
            if (stale.Contains(node))
                continue;
            // 逐文件询问对应站点。同一父节点下的附件和正文可以有不同身份要求。
            var file = node.File!;
            var name = Path.GetFileName(output.Path);
            if (file.Profile is { } profile && !profile.Supports(output.Options))
            {
                result.Problems.Add(name + " · 所选规格已不可用，请调整。");
                continue;
            }
            if (selection.ChangedIntent(node, output) is { } requested)
            {
                result.Changes.Add(new(node, requested.Requested, output.Options,
                    requested.Extension, Path.GetExtension(output.Path)));
                result.Problems.Add(name + " · 原输出规格已变化，请确认当前规格。");
                continue;
            }
            if (skipped[i] != OutputHistory.MatchKind.None)
            {
                result.matches.Add((output, skipped[i]));
                if (skipped[i] == OutputHistory.MatchKind.Saved) result.Downloaded++;
                else result.Queued++;
                continue;
            }
            var availability = results[i]!;
            if (availability.Access is Access.Required or Access.Denied or Access.Unknown)
            {
                if (availability.Access == Access.Required)
                    result.LoginSites.Add(availability.LoginSite!);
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
                result.KnownBytes = AddBytes(result.KnownBytes, bytes);
            else
                result.UnknownSizes++;
            result.TemporaryBytes = AddBytes(result.TemporaryBytes, availability.TemporaryBytes);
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
            result.ready.Add((node, target));
        }
        token.ThrowIfCancellationRequested();
        progress?.Invoke(planned.Count, planned.Count, "");
        // 同卷移动不重复计费。策略声明可能与成品同时存在的输入和中间文件。
        if (result.Ready.Count > 0)
            workspace.Storage.CheckDirectory(directory, result.RequiredBytes);
        result.owner = selection;
        result.destination = directory;
        result.plan = planned;
        return result;
    }
}
