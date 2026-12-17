using System.Runtime.ExceptionServices;
using TargetKey = (string Id, bool Self);

namespace VideoDownload.Core;

// 节点路径用于定位。显式文件另存稳定引用，不持有旧节点、能力或加载器。
internal record FileIntent(ResourceRef Reference, string Title, TypeHint Type, bool Selected)
{
    public bool Matches(Node node) => node.File?.Reference == Reference;
}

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

    // 目录沿整条路径匹配。单文件允许用户手动展开后按节点和资源引用重新找回。
    public Node? Locate(Node owner)
    {
        foreach (var id in Path)
        {
            var child = owner.CurrentChildren.FirstOrDefault(n => n.Id == id);
            if (child == null)
                return null;
            owner = child;
        }
        return owner;
    }
}

/// <summary>
/// 一次内容选择会话，与 Avalonia 控件生命周期独立。折叠、筛选和切换主题都能重新绘制同一份状态。
/// branches 保存子树的选择意图，exceptions 只覆盖节点自身的文件，二者均不依赖加载顺序。
/// </summary>
public sealed class Selection(Catalog catalog, Settings? settings = null)
{
    public Catalog Catalog { get; } = catalog;
    public HashSet<string> Expanded { get; } = [catalog.Root.Id];
    public HashSet<string> Folders { get; } =
        catalog.Folders.Where(r => r.Enabled).Select(r => r.Id).ToHashSet();
    private readonly HashSet<(string Node, ResourceRef File)> submitted = [];
    public bool Numbered { get; set; } = true;
    private readonly Dictionary<TypeKey, bool> enabled = [];
    private readonly Dictionary<OptionGroup, Options> grouped = [];
    private readonly Dictionary<(string Node, ResourceRef File), OutputIntent?> overrides = [];
    private readonly Dictionary<ResourceRef, OutputIntent> history = [];
    private readonly Dictionary<(ResourceRef File, Options Options, string? Scope), string> verified = [];
    // 同一位置的自身文件与目录范围可以同时缺失，也可以分别恢复。
    private readonly Dictionary<string, Dictionary<TargetKey, RefreshTarget>> missing = [];
    private bool Active(RefreshTarget target) =>
        target.File is not { } file || Enabled(file.Type.Key, file.Type.Enabled);

    // 父目录未选且旧行已隐藏时，仍要能在面板重新开启原先单选的文件类型。
    internal IEnumerable<TypeHint> DeferredTypes =>
        exceptions.Values.Where(intent => intent.Selected).Select(intent => intent.Type);

    public IEnumerable<string> MissingSelections =>
        missing.Values.SelectMany(items => items.Where(p => Active(p.Value))
            .DistinctBy(p => p.Key.Id).Select(p => p.Value.Title));

    // 外层目录已换新，关闭的可选项仍保留路径。重新启用时只补齐路径上尚未找到的下一层。
    private bool NeedsTarget(Node node)
    {
        foreach (var (owner, items) in missing)
        foreach (var target in items.Values)
        {
            if (!Active(target))
                continue;
            // 只有原路径上第一个缺少子节点的目录可以继续查页。移动后的同名目录须由用户展开。
            var current = Nodes.FirstOrDefault(n => n.Id == owner);
            int i = 0;
            while (current != null && current != node && i < target.Path.Length)
            {
                var id = target.Path[i++];
                current = current.CurrentChildren.FirstOrDefault(child => child.Id == id);
            }
            if (current != node)
                continue;
            if (i < target.Path.Length)
            {
                if (!node.CurrentChildren.Any(child => child.Id == target.Path[i]))
                    return true;
            }
            else if (target.ExploredPages > 0 && (node.RefreshPending || node.LoadedPages < target.ExploredPages))
                return true;
        }
        return false;
    }
    private readonly Settings preferences = settings ?? new();

    public bool Enabled(TypeKey key, bool initial)
    {
        enabled.TryAdd(key, initial);
        return enabled[key];
    }

    public bool Enabled(Resource file) => Enabled(file.Kind, file.Default);
    public void Enable(TypeKey key, bool value) => enabled[key] = value;

    public static IEnumerable<string> Counts(IEnumerable<Resource> files) =>
        files.Where(f => !string.IsNullOrEmpty(f.CountId)).DistinctBy(f => f.CountKey)
            .GroupBy(f => f.Unit).Select(g => $"{g.Count()} {g.Key}");

    public Options Batch(Resource file)
    {
        var profile = file.Profile!;
        var group = OptionGroup.For(file);
        if (grouped.TryGetValue(group, out var value))
            return value;
        return grouped[group] = profile.Preference(preferences.ProfilePreferences.GetValueOrDefault(group.PreferenceKey), true)
            ?? profile.Preference(preferences.DefaultOptions, false)
            ?? profile.Defaults;
    }

    public void SetBatch(Resource file, Options value) => grouped[OptionGroup.For(file)] = value.ForBatch();

    // null 是显式恢复统一设置，避免下一次预览再次套用历史值。
    public void Override(Node node, Options? value)
    {
        var file = node.File!;
        overrides[Position(node)] = value == null ? null
            : OutputIntent.For(file, value, verified.GetValueOrDefault((file.Reference, value, OptionGroup.Scope(file, value))));
    }

    private static (string Node, ResourceRef File) Position(Node node) =>
        (node.Id, node.File!.Reference);

    public bool IsSubmitted(Node node) => node.File != null && submitted.Contains(Position(node));

    public void MarkSubmitted(Node node)
    {
        submitted.Add(Position(node));
        exceptions.Remove(node.Id);
    }

    private OutputIntent? Individual(Node node) => overrides.TryGetValue(Position(node), out var value)
        ? value : history.GetValueOrDefault(node.File!.Reference);

    public bool HasOverride(Node node) => Individual(node) != null;

    // 偏好允许回退。历史和单文件指定的成品若因能力变化丢失选项，必须先确认。
    internal OutputIntent? ChangedIntent(Node node, Output proposed)
    {
        var intent = Individual(node);
        return intent != null && !intent.Matches(node.File!, proposed) ? intent : null;
    }

    // 历史按稳定引用回填，延迟加载的文件也可命中。多种历史规格不能任意选取其中一种。
    public bool Restore(IEnumerable<Output> outputs)
    {
        bool ambiguous = false;
        foreach (var group in outputs.GroupBy(o => o.File))
        {
            var choices = group.Select(OutputIntent.From).Distinct().ToList();
            if (choices.Count == 1)
                history[group.Key] = choices[0];
            else
                ambiguous = true;
        }
        return !ambiguous;
    }

    public Options For(Node node)
    {
        var file = node.File!;
        if (file.Profile is not { } profile)
            return new();
        return profile.Effective(Individual(node)?.ForCurrentGroup(file) ?? Batch(file));
    }

    /// <summary>刷新后按原节点和资源引用恢复预览。失效目录中的旧行不能继续使用。</summary>
    public async Task<Node?> ResolvePreview(string id, Resource file, Options options, CancellationToken token)
    {
        // 换号时未选中的目录可以延迟刷新，用户点击预览后才需要核对它。
        var pending = Nodes.FirstOrDefault(n => n.RefreshPending && n.LoadedNodes.Any(child => child.Id == id));
        if (pending != null && pending.State != LoadState.Failed)
            await Expand(pending, token, id);

        var node = Nodes.FirstOrDefault(n => n.Id == id);
        if (node?.File is not { Previewable: true } current || current.Site != file.Site
            || current.Key != file.Key || For(node) != options)
            return null;
        return node;
    }

    public void Remember(IEnumerable<Node> submitted)
    {
        foreach (var file in submitted.Select(n => n.File!).Where(f => f.Profile != null)
            .DistinctBy(OptionGroup.For))
            preferences.ProfilePreferences[OptionGroup.For(file).PreferenceKey] = file.Profile!.Effective(Batch(file));
    }

    internal void ConfirmExtension(Resource file, Options options, string extension) =>
        verified[(file.Reference, options, OptionGroup.Scope(file, options))] = extension;

    public string[]? ScopeIds { get; private set; } = catalog.Initial;
    // 首次定位时绑定完整路径。缺少定位信息的选择不能静默缩小提交范围。
    private sealed class BranchChoice(bool selected)
    {
        private string[]? path;
        public bool Selected => selected;
        public bool Located => path != null;
        public bool Matches(List<string> current) => (path ??= current.ToArray()).SequenceEqual(current);
    }
    private readonly Dictionary<string, BranchChoice> branches = catalog.Initial.Distinct().ToDictionary(
        id => id, _ => new BranchChoice(true));
    internal IEnumerable<string> SelectionIssues()
    {
        if (branches.Values.Any(b => b.Selected && !b.Located))
        {
            Effective();
            var count = branches.Values.Count(b => b.Selected && !b.Located);
            if (count > 0)
                yield return $"所选范围有 {count} 个目标尚未定位，请展开目录或重新选择范围。";
        }
        foreach (var title in MissingSelections)
            yield return title + " · 账号变化后未找到所选内容，请确认是否跳过。";
    }

    private readonly HashSet<string> activeBranches = [];
    // 选中和取消都绑定原资源。替代项不能冒充单选目标，也不继承原文件的取消。
    private readonly Dictionary<string, FileIntent> exceptions = [];
    public IEnumerable<Node> Nodes => Catalog.Root.CurrentTree();

    /// <summary>
    /// 切换快捷范围时替换选择并清除局部例外。类型开关、目录偏好和已提交记录继续保留。
    /// </summary>
    public void Select(params string[] targets)
    {
        ScopeIds = targets;
        missing.Clear();
        exceptions.Clear();
        branches.Clear();
        foreach (var id in targets)
            branches[id] = new(true);
    }

    /// <summary>
    /// self 为真时仅修改当前文件。操作整个分支时清除该范围内的旧例外，
    /// 新加载的后代会继承本次选择，其他分支的状态不动。
    /// </summary>
    public void Toggle(Node node, bool value, bool self = false)
    {
        ScopeIds = null;
        ForgetMissing(node, self);
        if (self)
        {
            if (node.File is { } file)
                exceptions[node.Id] = new(file.Reference, node.Title, new(file.Kind, file.Type, file.Default), value);
            return;
        }
        foreach (var item in node.Walk())
        {
            exceptions.Remove(item.Id);
            branches.Remove(item.Id);
        }
        branches[node.Id] = new(value);
    }

    // 消失的节点不在 Walk 中。重选父分支时也要撤销其旧目标，避免下次换号时重新勾选。
    private void ForgetMissing(Node node, bool self)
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
                exceptions.Remove(key.Id);
                if (!self)
                    branches.Remove(key.Id);
            }
            if (targets.Count == 0)
                missing.Remove(owner);
        }
    }

    /// <summary>
    /// 从根向下传递最近祖先的显式选择。每次重新计算使延迟加载的节点自动继承正确状态。
    /// </summary>
    public Dictionary<string, bool> Effective()
    {
        var flags = new Dictionary<string, bool>();
        var path = new List<string>();
        activeBranches.Clear();
        void Visit(Node node, bool inherited)
        {
            path.Add(node.Id);
            var selected = inherited;
            if (branches.TryGetValue(node.Id, out var branch) && branch.Matches(path))
            {
                selected = branch.Selected;
                if (selected)
                    activeBranches.Add(node.Id);
            }
            flags[node.Id] = selected;
            foreach (var child in node.Children)
                Visit(child, selected);
            path.RemoveAt(path.Count - 1);
        }
        Visit(Catalog.Root, false);
        return flags;
    }

    /// <summary>
    /// 最终可提交状态还要排除已提交文件和临时关闭的类型，过滤不会清除手动勾选。
    /// </summary>
    public bool Picked(Node n, Dictionary<string, bool> flags)
    {
        if (n.File is not { } file || IsSubmitted(n) || !Enabled(file))
            return false;
        if (!exceptions.TryGetValue(n.Id, out var intent))
            return flags[n.Id];
        return intent.Selected ? intent.Matches(n) : !intent.Matches(n) && flags[n.Id];
    }

    private bool ExplicitBranch(Node node) => activeBranches.Contains(node.Id);

    /// <summary>
    /// 只有明确标记为可选类型的加载器才能按类型跳过，普通目录始终需要展开核对。
    /// </summary>
    public bool CanExpand(Node n) =>
        n.HasMore && (n.OptionalTypes.Length == 0 || n.OptionalTypes.Any(hint => Enabled(hint.Key, hint.Enabled)));

    // 可展开不代表阻止提交。未探索的按需分支只响应显式选择。
    // 失效加载器还要覆盖单独勾选的文件，不能只看父目录是否选中。
    public bool NeedsResolution(Node node, Dictionary<string, bool> flags)
    {
        if (!CanExpand(node))
            return false;
        if (flags[node.Id] && (!node.LoadOnlyOnDemand || ExplicitBranch(node)))
            return true;
        return NeedsTarget(node) || node.RefreshPending
            && node.LoadedNodes.Any(child => ExplicitBranch(child) || Picked(child, flags));
    }

    internal IEnumerable<Node> PendingResolution()
    {
        var flags = Effective();
        return Nodes.Where(node => NeedsResolution(node, flags));
    }

    public bool HasPendingResolution() => PendingResolution().Any();

    // 首次展示至多取一个选中加载器的可选内容，不依赖正文位置，也不自动翻到下一页。
    internal Node? OptionalSample() => PendingResolution().FirstOrDefault(n =>
        n.OptionalTypes.Length > 0 && (n.State == LoadState.Unloaded || n.RefreshPending));

    public async Task RefreshIdentity(string site, CancellationToken token, string? focusId = null)
    {
        // 先标记所有相关目录，再发请求。即使中途取消，其余旧内容也不能直接提交。
        var affected = Catalog.InvalidateIdentity(site);
        verified.Clear();

        var flags = Effective();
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
            await node.Expand(token, Catalog.Site);
            ReconcileMissing();
            return;
        }

        var flags = Effective();
        var targets = new Dictionary<TargetKey, RefreshTarget>(missing.GetValueOrDefault(node.Id) ?? []);
        var path = new List<string>();
        RefreshTarget? focus = null;
        bool Explored(Node n) => n.LoadOnlyOnDemand && flags[n.Id] && !ExplicitBranch(n) && n.LoadedPages > 0
            && n.LoadedNodes.Any(item => flags[item.Id] && Picked(item, flags));
        // 加载器本身失效时 NodePages 已负责重放原页数，仍须检查重放结果是否为空。
        if (Explored(node))
            targets[(node.Id, false)] = new(node.Title, [], ExploredPages: node.LoadedPages);
        void Collect(Node child)
        {
            path.Add(child.Id);
            if (exceptions.GetValueOrDefault(child.Id) is { Selected: true } intent)
                targets[(child.Id, true)] = new(intent.Title, path.ToArray(), intent);
            if (ExplicitBranch(child))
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
        await node.Expand(token, Catalog.Site, async (items, ct) =>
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
                    await node.Expand(token, Catalog.Site);
                    child = node.CurrentChildren.FirstOrDefault(n => n.Id == childId);
                }
                node = child;
            }
            if (node == null)
                continue;
            // 继承选择只重放已探索页。直接勾选的目录仍由 ResolveBranches 补齐。
            while (node.LoadedPages < target.ExploredPages && CanExpand(node))
                await node.Expand(token, Catalog.Site);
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
                    flags ??= Effective();
                    if (!node.LoadedRoots.SelectMany(n => n.CurrentTree()).Any(n => flags[n.Id] && Picked(n, flags)))
                        continue;
                }
                targets.Remove(key);
            }
            if (targets.Count == 0)
                missing.Remove(owner);
        }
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
        while (PendingResolution().FirstOrDefault(n => !blocked.Contains(n)) is { } next)
        {
            token.ThrowIfCancellationRequested();
            try { await Expand(next, token); }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                blocked.Add(next);
                blocked.UnionWith(next.LoadedNodes);
                failures.Add(new(next, e));
            }
        }
        return failures;
    }

    /// <summary>
    /// 预览与提交共用这一次路径推导。递归时只传递启用的目录和最近的原始序号。
    /// 同一正文下的多个文件继承同一编号。改变目录规则不会修改原树，也不会创建磁盘文件。
    /// </summary>
    public List<(Node Node, Output Output)> Plan(string directory)
    {
        var flags = Effective();
        var outputs = new List<(Node, Output)>();
        void Visit(Node node, string path, string? number)
        {
            if (node.Folder != null && Folders.Contains(node.Folder))
                path = Path.Combine(path, Safe(node.Title));
            number = node.Number ?? number;
            if (node.File is { } file && Picked(node, flags))
            {
                var alreadyNumbered =
                    number != null
                    && System.Text.RegularExpressions.Regex.IsMatch(
                        node.Title,
                        "^" + System.Text.RegularExpressions.Regex.Escape(number) + @"[\s._-]"
                    );
                var prefix = Numbered && number != null && !alreadyNumbered ? number + " " : "";
                var options = For(node);
                var ext = verified.GetValueOrDefault((file.Reference, options, OptionGroup.Scope(file, options)))
                    ?? file.Profile?.Choice(options)?.Extension ?? file.Extension;
                // 无效后缀只在预览中使用安全占位，预检会明确拒绝。
                if (!OutputProfile.ValidExtension(ext))
                    ext = "invalid";
                var name = Safe(prefix + node.Title) + "." + ext;
                outputs.Add(
                    (node, new Output(file.Reference, Path.Combine(path, name), options)
                        { OptionScope = OptionGroup.Scope(file, options) })
                );
            }
            foreach (var child in node.CurrentChildren)
                Visit(child, path, number);
        }
        Visit(Catalog.Root, directory, null);
        return outputs;
    }

    /// <summary>
    /// 清理单个路径片段，防止来源标题引入分隔符、上级目录或 Windows 保留设备名。
    /// </summary>
    public static string Safe(string value)
    {
        var clean = new string(
            value
                .Select(c =>
                    Path.GetInvalidFileNameChars().Contains(c) || c is '/' or '\\' ? '_' : c
                )
                .Take(110)
                .ToArray()
        )
            .Trim()
            .TrimEnd('.', ' ');
        if (clean.Length == 0)
            return "_";
        if (
            System.Text.RegularExpressions.Regex.IsMatch(
                clean,
                @"^(CON|PRN|AUX|NUL|COM\d|LPT\d)(\.|$)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase
            )
        )
            return "_" + clean;
        return clean;
    }
}
