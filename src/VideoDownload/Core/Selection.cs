using System.Runtime.ExceptionServices;

namespace VideoDownload.Core;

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
    private readonly HashSet<(string Node, string Site, string Key)> submitted = [];
    public bool Numbered { get; set; } = true;
    private readonly Dictionary<TypeKey, bool> enabled = [];
    private readonly Dictionary<OptionGroup, Options> grouped = [];
    private readonly Dictionary<(string Node, string Site, string Key), Options?> overrides = [];
    private readonly Dictionary<(string Site, string Key), Options> history = [];
    private readonly Dictionary<(string Site, string Key, Options Options), string> verified = [];
    // 明确勾选的节点若在新身份下消失，保留标题供用户在预检时确认。
    private readonly Dictionary<string, Dictionary<string, RefreshTarget>> missing = [];
    public IEnumerable<string> MissingSelections => missing.Values.SelectMany(items => items.Values).Select(t => t.Title);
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
        Options?[] candidates = [
            preferences.ProfilePreferences.GetValueOrDefault(group.PreferenceKey),
            preferences.DefaultOptions,
        ];
        foreach (var candidate in candidates.OfType<Options>())
        {
            if ((profile.Media != null) != (candidate.Media != null))
                continue;
            var effective = profile.Effective(candidate.ForBatch());
            if (profile.Supports(effective))
                return grouped[group] = effective;
        }
        return grouped[group] = profile.Defaults;
    }

    public void SetBatch(Resource file, Options value) => grouped[OptionGroup.For(file)] = value.ForBatch();

    // null 是显式恢复统一设置，避免下一次预览再次套用历史值。
    public void Override(Node node, Options? value) => overrides[Position(node)] = value;

    private static (string Node, string Site, string Key) Position(Node node) =>
        (node.Id, node.File!.Site, node.File.Key);

    public bool IsSubmitted(Node node) => node.File != null && submitted.Contains(Position(node));

    public void MarkSubmitted(Node node)
    {
        submitted.Add(Position(node));
        exceptions.Remove(node.Id);
    }

    private Options? Individual(Node node) => overrides.TryGetValue(Position(node), out var value)
        ? value : history.GetValueOrDefault((node.File!.Site, node.File.Key));

    public bool HasOverride(Node node) => Individual(node) != null;

    // 历史按稳定引用回填，延迟加载的文件也可命中。多种历史规格不能任意选取其中一种。
    public bool Restore(IEnumerable<Output> outputs)
    {
        bool ambiguous = false;
        foreach (var group in outputs.GroupBy(o => (o.File.Site, o.File.Key)))
        {
            var choices = group.Select(o => o.Options).Distinct().ToList();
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
        return profile.Effective(Individual(node) ?? Batch(file));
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

    public void Remember(IEnumerable<Output> submitted)
    {
        foreach (var file in submitted.Select(o => o.File).Where(f => f.Profile != null)
            .DistinctBy(OptionGroup.For))
            preferences.ProfilePreferences[OptionGroup.For(file).PreferenceKey] = file.Profile!.Effective(Batch(file));
    }

    internal void ConfirmExtension(Resource file, Options options, string extension) =>
        verified[(file.Site, file.Key, options)] = extension;

    public string[]? ScopeIds { get; private set; } = catalog.Initial;
    private readonly Dictionary<string, bool> branches = catalog.Initial.ToDictionary(
        id => id,
        _ => true
    );
    // 缺少记录表示继承，null 表示明确取消，选中时绑定该位置的原文件。
    private readonly Dictionary<string, FileIntent?> exceptions = [];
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
            branches[id] = true;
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
            exceptions[node.Id] = value && node.File is { } file ? new(file.Site, file.Key, node.Title) : null;
            return;
        }
        foreach (var item in node.Walk())
        {
            exceptions.Remove(item.Id);
            branches.Remove(item.Id);
        }
        branches[node.Id] = value;
    }

    // 消失的节点不在 Walk 中。重选父分支时也要撤销其旧目标，避免下次换号时重新勾选。
    private void ForgetMissing(Node node, bool self)
    {
        if (missing.Count == 0)
            return;
        var subtree = self ? null : node.Walk().Select(n => n.Id).ToHashSet();
        foreach (var (owner, targets) in missing.ToArray())
        {
            foreach (var (id, target) in targets.ToArray())
            {
                if (self ? id != node.Id || target.File == null
                    : !subtree!.Contains(owner) && !target.Path.Contains(node.Id))
                    continue;
                targets.Remove(id);
                exceptions.Remove(id);
                if (!self)
                    branches.Remove(id);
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
        void Visit(Node node, bool inherited)
        {
            var selected = branches.GetValueOrDefault(node.Id, inherited);
            flags[node.Id] = selected;
            foreach (var child in node.Children)
                Visit(child, selected);
        }
        Visit(Catalog.Root, false);
        return flags;
    }

    /// <summary>
    /// 最终可提交状态还要排除已提交文件和临时关闭的类型，过滤不会清除手动勾选。
    /// </summary>
    public bool Picked(Node n, Dictionary<string, bool> flags) =>
        n.File is { } file
        && !IsSubmitted(n)
        && Enabled(file)
        && (exceptions.TryGetValue(n.Id, out var intent) ? intent?.Matches(n) == true : flags[n.Id]);

    private bool ExplicitBranch(Node node) => branches.GetValueOrDefault(node.Id);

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
        return node.RefreshPending && (missing.ContainsKey(node.Id)
            || node.LoadedNodes.Any(child => ExplicitBranch(child) || Picked(child, flags)));
    }

    internal IEnumerable<Node> PendingResolution()
    {
        var flags = Effective();
        return Nodes.Where(node => NeedsResolution(node, flags));
    }

    public bool HasPendingResolution() => PendingResolution().Any();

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
            await node.Expand(token);
            ReconcileMissing();
            return;
        }

        var targets = new Dictionary<string, RefreshTarget>(missing.GetValueOrDefault(node.Id) ?? []);
        var path = new List<string>();
        RefreshTarget? focus = null;
        void Collect(Node child)
        {
            path.Add(child.Id);
            if (exceptions.GetValueOrDefault(child.Id) is { } intent)
                targets[child.Id] = new(intent.Title, path.ToArray(), intent);
            else if (ExplicitBranch(child))
                targets[child.Id] = new(child.Title, path.ToArray());
            if (child.Id == focusId && !targets.ContainsKey(child.Id))
                focus = new(child.Title, path.ToArray());
            foreach (var descendant in child.Children)
                Collect(descendant);
            path.RemoveAt(path.Count - 1);
        }
        foreach (var child in node.LoadedRoots)
            Collect(child);
        await node.Refresh(focus == null ? targets.Values : targets.Values.Append(focus), token);
        if (node.RefreshPending)
            return;

        if (targets.Count > 0)
            missing[node.Id] = targets;
        ReconcileMissing();
    }

    private void ReconcileMissing()
    {
        if (missing.Count == 0)
            return;
        var found = Nodes.ToDictionary(n => n.Id);
        foreach (var (owner, targets) in missing.ToArray())
        {
            foreach (var (id, target) in targets.ToArray())
                if (found.TryGetValue(id, out var node) && target.Matches(node))
                    targets.Remove(id);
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
                var ext = verified.GetValueOrDefault((file.Site, file.Key, options))
                    ?? file.Profile?.Choice(options)?.Extension ?? file.Extension;
                // 无效后缀只在预览中使用安全占位，预检会明确拒绝。
                if (!OutputProfile.ValidExtension(ext))
                    ext = "invalid";
                var name = Safe(prefix + node.Title) + "." + ext;
                outputs.Add(
                    (node, new Output(file, Path.Combine(path, name), options))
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
