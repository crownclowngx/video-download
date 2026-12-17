using System.Runtime.ExceptionServices;
using TargetKey = (string Id, bool Self);

namespace VideoDownload.Core;

internal record RefreshTarget(string Title, string[] Path, FileIntent? File = null, int ExploredPages = 0)
{
    // 已定位并读完原范围即可停止查页。该范围是否仍有选中文件，要在新树发布后判断。
    public bool Reached(Node node)
    {
        if (File != null)
            return File.Matches(node);
        if (ExploredPages > 0)
            return !node.RefreshPending && (node.LoadedPages >= ExploredPages || !node.HasMore);
        return node.CurrentTree().Any(n => n.File != null || n.HasMore);
    }

    // 定位和自动补全共用路径前缀。第一个未命中的父节点才可继续请求。
    public (Node Node, int Depth) Follow(Node owner)
    {
        int depth = 0;
        foreach (var id in Path)
        {
            var child = owner.CurrentChildren.FirstOrDefault(n => n.Id == id);
            if (child == null)
                break;
            owner = child;
            depth++;
        }
        return (owner, depth);
    }

    public Node? Locate(Node owner)
    {
        var (node, depth) = Follow(owner);
        return depth == Path.Length ? node : null;
    }
}

/// <summary>会话决定哪些范围需要恢复，NodePages 负责游标、请求和原子发布。</summary>
internal sealed class SelectionRecovery(Catalog catalog, SelectionState state)
{
    private int selectionVersion;
    public void InvalidateBatch() => selectionVersion++;

    private IEnumerable<Node> Nodes => catalog.Root.CurrentTree();
    public void Clear() => missing.Clear();

    // 同一位置的自身文件与目录范围可以同时缺失，也可以分别恢复。
    private readonly Dictionary<string, Dictionary<TargetKey, RefreshTarget>> missing = [];
    private bool Active(RefreshTarget target) =>
        target.File is not { } file || state.Enabled(file.Type.Key, file.Type.Enabled);

    public IEnumerable<string> MissingSelections =>
        missing.Values.SelectMany(items => items.Where(p => Active(p.Value))
            .DistinctBy(p => p.Key.Id).Select(p => p.Value.Title));

    private bool NeedsTarget(Node node)
    {
        foreach (var (owner, items) in missing)
        {
            foreach (var target in items.Values)
            {
                if ((node.Id != owner && !target.Path.Contains(node.Id)) || !Active(target))
                    continue;
                var start = node.Id == owner ? node : Nodes.FirstOrDefault(n => n.Id == owner);
                if (start == null)
                    continue;
                var (last, depth) = target.Follow(start);
                if (node == last && (depth < target.Path.Length || target.ExploredPages > 0
                    && (node.RefreshPending || node.LoadedPages < target.ExploredPages)))
                    return true;
            }
        }
        return false;
    }

    // 消失的节点不在 Walk 中。重选父分支时也要撤销其旧目标，避免下次换号时重新勾选。
    public void ForgetMissing(Node node, bool self)
    {
        if (missing.Count == 0)
            return;
        var subtree = self ? null : node.Walk().Select(n => n.Id).ToHashSet();
        foreach (var (owner, targets) in missing.ToArray())
        {
            foreach (var (key, target) in targets.ToArray())
            {
                if (self ? key != (node.Id, true)
                    : !subtree!.Contains(owner) && !target.Path.Contains(node.Id))
                    continue;
                targets.Remove(key);
                state.Forget(key.Id, self);
            }
            if (targets.Count == 0)
                missing.Remove(owner);
        }
    }

    /// <summary>
    /// 只有明确标记为可选类型的加载器才能按类型跳过，普通目录始终需要展开核对。
    /// </summary>
    public bool CanExpand(Node n) =>
        n.HasMore && (n.OptionalTypes.Length == 0 || n.OptionalTypes.Any(hint => state.Enabled(hint.Key, hint.Enabled)));

    // 可展开不代表阻止提交。未探索的按需分支只响应显式选择。
    // 失效加载器还要覆盖单独勾选的文件，不能只看父目录是否选中。
    public bool NeedsResolution(Node node, Dictionary<string, bool> flags)
    {
        if (!CanExpand(node))
            return false;
        if (flags[node.Id] && (!node.LoadOnlyOnDemand || state.ExplicitBranch(node)))
            return true;
        return NeedsTarget(node) || node.RefreshPending
            && node.LoadedNodes.Any(child => state.ExplicitBranch(child) || state.Picked(child, flags));
    }

    internal IEnumerable<Node> PendingResolution()
    {
        var flags = state.Effective();
        return Nodes.Where(node => NeedsResolution(node, flags));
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

    public async Task RefreshIdentity(string site, CancellationToken token, string? focusId = null)
    {
        // 先标记所有相关目录，再发请求。即使中途取消，其余旧内容也不能直接提交。
        var affected = catalog.InvalidateIdentity(site);

        var flags = state.Effective();
        var replaced = new HashSet<Node>();
        ExceptionDispatchInfo? failure = null;
        foreach (var node in affected)
        {
            token.ThrowIfCancellationRequested();
            if (replaced.Contains(node) || !node.RefreshPending)
                continue;
            // 预览可能来自未勾选的文件。只为本次操作定位，不改变提交范围。
            var focused = focusId != null && node.LoadedNodes.Any(child => child.Id == focusId);
            if (!focused && !NeedsResolution(node, flags))
                continue;
            // 父加载器的旧子树即将被替换，不再向其中的嵌套加载器发请求。
            replaced.UnionWith(node.LoadedNodes);
            try
            {
                while (node.RefreshPending)
                    await Expand(node, token, focused ? focusId : null);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                // 保留失败供用户重试，同时刷新其余互相独立的目录。
                failure ??= ExceptionDispatchInfo.Capture(e);
            }
        }
        failure?.Throw();
    }

    /// <summary>手动展开、重试和自动补全共用同一套身份刷新规则。</summary>
    public async Task Expand(Node node, CancellationToken token, string? focusId = null)
    {
        if (!node.RefreshPending)
        {
            await node.Expand(token, catalog.Site);
            ReconcileMissing();
            return;
        }

        var flags = state.Effective();
        var targets = new Dictionary<TargetKey, RefreshTarget>(missing.GetValueOrDefault(node.Id) ?? []);
        var path = new List<string>();
        RefreshTarget? focus = null;
        bool Explored(Node n) => n.LoadOnlyOnDemand && flags[n.Id] && !state.ExplicitBranch(n) && n.LoadedPages > 0
            && n.LoadedNodes.Any(item => flags[item.Id] && state.Picked(item, flags));
        // 加载器本身失效时 NodePages 已负责重放原页数，仍须检查重放结果是否为空。
        if (Explored(node))
            targets[(node.Id, false)] = new(node.Title, [], ExploredPages: node.LoadedPages);
        void Collect(Node child)
        {
            path.Add(child.Id);
            if (state.SelectedFile(child) is { } intent)
                targets[(child.Id, true)] = new(intent.Title, path.ToArray(), intent);
            if (state.ExplicitBranch(child))
                targets[(child.Id, false)] = new(child.Title, path.ToArray());
            else if (Explored(child))
                targets[(child.Id, false)] = new(child.Title, path.ToArray(), ExploredPages: child.LoadedPages);
            if (child.Id == focusId)
                focus = new(child.Title, path.ToArray());
            foreach (var descendant in child.Children)
                Collect(descendant);
            path.RemoveAt(path.Count - 1);
        }
        foreach (var child in node.LoadedRoots)
            Collect(child);
        var remaining = targets.Where(p => p.Value.Path.Length > 0 && Active(p.Value)).ToDictionary();
        if (focus != null)
            remaining.TryAdd((focus.Path[^1], true), focus);
        await node.Expand(token, catalog.Site, async (items, ct) =>
        {
            if (remaining.Count > 0)
                await RestorePaths(items, remaining, ct);
            return remaining.Count > 0;
        });
        if (node.RefreshPending)
            return;

        if (targets.Count > 0)
            missing[node.Id] = targets;
        ReconcileMissing();
    }

    // 仅在尚未发布的新页上恢复原路径。找不到中间目录时不遍历无关分支。
    private async Task RestorePaths(List<Node> roots, Dictionary<TargetKey, RefreshTarget> remaining,
        CancellationToken token)
    {
        foreach (var (key, target) in remaining.ToArray())
        {
            var node = roots.FirstOrDefault(n => n.Id == target.Path[0]);
            foreach (var childId in target.Path.Skip(1))
            {
                if (node == null)
                    break;
                var child = node.CurrentChildren.FirstOrDefault(n => n.Id == childId);
                while (child == null && CanExpand(node))
                {
                    await node.Expand(token, catalog.Site);
                    child = node.CurrentChildren.FirstOrDefault(n => n.Id == childId);
                }
                node = child;
            }
            if (node == null)
                continue;
            // 继承选择只重放已探索页。直接勾选的目录仍由 ResolveBranches 补齐。
            while (node.LoadedPages < target.ExploredPages && CanExpand(node))
                await node.Expand(token, catalog.Site);
            if (target.Reached(node))
                remaining.Remove(key);
        }
    }

    private void ReconcileMissing()
    {
        if (missing.Count == 0)
            return;
        var found = Nodes.ToDictionary(n => n.Id);
        Dictionary<string, bool>? flags = null;
        foreach (var (owner, targets) in missing.ToArray())
        {
            foreach (var (key, target) in targets.ToArray())
            {
                var node = key.Self ? found.GetValueOrDefault(key.Id)
                    : found.TryGetValue(owner, out var parent) ? target.Locate(parent) : null;
                if (node == null || !target.Reached(node))
                    continue;
                // 只检查本加载器已发布的后代。自身正文、静态兄弟和空分组不能替代已探索的文件。
                if (target.ExploredPages > 0)
                {
                    flags ??= state.Effective();
                    if (!node.LoadedRoots.SelectMany(n => n.CurrentTree()).Any(n => flags[n.Id] && state.Picked(n, flags)))
                        continue;
                }
                targets.Remove(key);
            }
            if (targets.Count == 0)
                missing.Remove(owner);
        }
    }
}
