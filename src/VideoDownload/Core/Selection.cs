using System.Runtime.ExceptionServices;

namespace VideoDownload.Core;

/// <summary>一次内容选择会话。统一协调树的选择、身份变化、输出计划和补全，不依赖窗口生命周期。</summary>
public sealed class Selection
{
    private readonly SelectionState state;
    private readonly SelectionRecovery recovery;
    private readonly OutputPlanner planner;
    private int selectionVersion;

    public Selection(Catalog catalog, Settings? settings = null)
    {
        Catalog = catalog;
        Expanded = [catalog.Root.Id];
        Folders = catalog.Folders.Where(r => r.Enabled).Select(r => r.Id).ToHashSet();
        state = new(catalog);
        recovery = new(catalog, state);
        planner = new(settings ?? new());
    }

    public Catalog Catalog { get; }
    public HashSet<string> Expanded { get; }
    public HashSet<string> Folders { get; }
    public bool Numbered { get; set; } = true;
    public IEnumerable<Node> Nodes => Catalog.Root.CurrentTree();
    public string[]? ScopeIds => state.ScopeIds;
    internal IEnumerable<TypeHint> DeferredTypes => state.DeferredTypes;
    public IEnumerable<string> MissingSelections => recovery.MissingSelections;

    public bool Enabled(TypeKey key, bool initial) => state.Enabled(key, initial);
    public bool Enabled(Resource file) => state.Enabled(file);
    public void Enable(TypeKey key, bool value)
    {
        selectionVersion++;
        state.Enable(key, value);
    }
    public bool IsSubmitted(Node node) => state.IsSubmitted(node);
    public void MarkSubmitted(Node node) => state.MarkSubmitted(node);
    public Dictionary<string, bool> Effective() => state.Effective();
    public bool Picked(Node n, Dictionary<string, bool> flags) => state.Picked(n, flags);

    public void Select(params string[] targets)
    {
        selectionVersion++;
        recovery.Clear();
        state.Select(targets);
    }

    public void Toggle(Node node, bool value, bool self = false)
    {
        selectionVersion++;
        recovery.ForgetMissing(node, self);
        state.Toggle(node, value, self);
    }

    internal IEnumerable<string> SelectionIssues()
    {
        if (state.UnlocatedCount > 0)
        {
            Effective();
            var count = state.UnlocatedCount;
            if (count > 0)
                yield return $"所选范围有 {count} 个目标尚未定位，请展开目录或重新选择范围。";
        }
        foreach (var title in MissingSelections)
            yield return title + " · 账号变化后未找到所选内容，请确认是否跳过。";
    }

    public static IEnumerable<string> Counts(IEnumerable<Resource> files) =>
        files.Where(f => !string.IsNullOrEmpty(f.CountId)).DistinctBy(f => f.CountKey)
            .GroupBy(f => f.Unit).Select(g => $"{g.Count()} {g.Key}");

    public Options Batch(Resource file) => planner.Batch(file);
    public void SetBatch(Resource file, Options value) => planner.SetBatch(file, value);
    public void Override(Node node, Options? value) => planner.Override(node, value);
    public bool HasOverride(Node node) => planner.HasOverride(node);
    public Options For(Node node) => planner.For(node);
    public bool Restore(IEnumerable<Output> outputs) => planner.Restore(outputs);
    public void Remember(IEnumerable<Node> submitted) => planner.Remember(submitted);
    internal OutputIntent? ChangedIntent(Node node, Output proposed) => planner.ChangedIntent(node, proposed);
    internal void ConfirmExtension(Resource file, Options options, string extension) =>
        planner.ConfirmExtension(file, options, extension);
    public List<(Node Node, Output Output)> Plan(string directory) =>
        planner.Plan(directory, Catalog.Root, state, Folders, Numbered);
    public static string Safe(string value) => OutputPlanner.Safe(value);

    public bool CanExpand(Node n) => recovery.CanExpand(n);
    public bool NeedsResolution(Node node, Dictionary<string, bool> flags) => recovery.NeedsResolution(node, flags);
    internal IEnumerable<Node> PendingResolution() => recovery.PendingResolution();
    public bool HasPendingResolution() => PendingResolution().Any();

    // 首次展示至多取一个选中加载器的可选内容，不依赖正文位置，也不自动翻到下一页。
    internal Node? OptionalSample() => PendingResolution().FirstOrDefault(n =>
        n.OptionalTypes.Length > 0 && (n.State == LoadState.Unloaded || n.RefreshPending));

    public Task RefreshIdentity(string site, CancellationToken token, string? focusId = null)
    {
        selectionVersion++;
        planner.InvalidateExtensions();
        return recovery.RefreshIdentity(site, token, focusId);
    }

    public Task Expand(Node node, CancellationToken token, string? focusId = null) =>
        recovery.Expand(node, token, focusId);

    /// <summary>刷新后按原节点和资源引用恢复预览。失效目录中的旧行不能继续使用。</summary>
    public async Task<Node?> ResolvePreview(string id, Resource file, Options options, CancellationToken token)
    {
        // 换号时未选中的目录可以延迟刷新，用户点击预览后才需要核对它。
        var pending = Nodes.FirstOrDefault(n => n.RefreshPending && n.LoadedNodes.Any(child => child.Id == id));
        if (pending != null && pending.State != LoadState.Failed)
            await Expand(pending, token, id);

        var node = Nodes.FirstOrDefault(n => n.Id == id);
        if (node?.File is not { Previewable: true } current || current.Site != file.Site
            || current.Key != file.Key || For(node) != options
            || OptionGroup.Scope(current, options) != OptionGroup.Scope(file, options))
            return null;
        return node;
    }

    /// <summary>每批结果可能增加新的待展开分支，持续检查到已选范围完整。</summary>
    public async Task ResolveSelected(CancellationToken token)
    {
        var failures = await ResolveBranches(token);
        if (failures.Count > 0)
            ExceptionDispatchInfo.Throw(failures[0].Error);
    }

    // 本轮每个失败加载器只尝试一次，继续处理所有独立的选中分支。
    internal record BranchFailure(Node Branch, Exception Error);
    internal async Task<List<BranchFailure>> ResolveBranches(CancellationToken token)
    {
        var failures = new List<BranchFailure>();
        var blocked = new HashSet<Node>();
        while (true)
        {
            // 普通追加页不会替换同批已定位节点。遇到身份重建或缺失路径时逐次重算。
            var version = selectionVersion;
            var batch = PendingResolution().Where(n => !blocked.Contains(n)).ToList();
            if (batch.Count == 0)
                break;
            if (batch.Any(n => n.RefreshPending) || MissingSelections.Any())
                batch = [batch[0]];
            foreach (var next in batch)
            {
                token.ThrowIfCancellationRequested();
                if (version != selectionVersion)
                    break;
                if (blocked.Contains(next))
                    continue;
                try { await Expand(next, token); }
                catch (Exception e) when (!token.IsCancellationRequested)
                {
                    blocked.Add(next);
                    blocked.UnionWith(next.LoadedNodes);
                    failures.Add(new(next, e));
                }
            }
        }
        return failures;
    }
}
