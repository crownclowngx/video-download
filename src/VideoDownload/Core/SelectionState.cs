namespace VideoDownload.Core;

// 节点路径用于定位。显式文件另存稳定引用，不持有旧节点、能力或加载器。
internal record FileIntent(ResourceRef Reference, string Title, TypeHint Type, bool Selected)
{
    public bool Matches(Node node) => node.File?.Reference == Reference;
}

/// <summary>按位置保存选择、取消和提交状态，仅从当前树计算勾选，不加载目录。</summary>
internal sealed class SelectionState(Catalog catalog)
{
    private readonly HashSet<(string Node, ResourceRef File)> submitted = [];
    private readonly Dictionary<TypeKey, bool> enabled = [];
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
    private readonly HashSet<Node> activeBranches = [];
    // 选中和取消都绑定原资源。替代项不能冒充单选目标，也不继承原文件的取消。
    private readonly Dictionary<string, FileIntent> exceptions = [];

    public int UnlocatedCount => branches.Values.Count(b => b.Selected && !b.Located);
    public FileIntent? SelectedFile(Node node) => exceptions.GetValueOrDefault(node.Id) is { Selected: true } file
        ? file : null;

    public void Forget(string id, bool self)
    {
        exceptions.Remove(id);
        if (!self)
            branches.Remove(id);
    }

    // 父目录未选且旧行已隐藏时，仍要能在面板重新开启原先单选的文件类型。
    internal IEnumerable<TypeHint> DeferredTypes =>
        exceptions.Values.Where(intent => intent.Selected).Select(intent => intent.Type);

    public bool Enabled(TypeKey key, bool initial)
    {
        enabled.TryAdd(key, initial);
        return enabled[key];
    }

    public bool Enabled(Resource file) => Enabled(file.Kind, file.Default);
    public void Enable(TypeKey key, bool value) => enabled[key] = value;

    public static (string Node, ResourceRef File) Position(Node node) =>
        (node.Id, node.File!.Reference);

    public bool IsSubmitted(Node node) => node.File != null && submitted.Contains(Position(node));

    public void MarkSubmitted(Node node)
    {
        submitted.Add(Position(node));
        exceptions.Remove(node.Id);
    }

    /// <summary>
    /// 切换快捷范围时替换选择并清除局部例外。类型开关、目录偏好和已提交记录继续保留。
    /// </summary>
    public void Select(params string[] targets)
    {
        ScopeIds = targets;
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
        if (self)
        {
            if (node.File is { } file)
                exceptions[node.Id] = new(file.Reference, node.Title, new(file.Kind, file.Type, file.Default), value);
            return;
        }
        foreach (var item in node.Walk())
            Forget(item.Id, false);
        branches[node.Id] = new(value);
    }

    /// <summary>
    /// 从根向下传递最近祖先的显式选择。每次重新计算使延迟加载的节点自动继承正确状态。
    /// </summary>
    public Dictionary<Node, bool> Effective()
    {
        var flags = new Dictionary<Node, bool>();
        var path = new List<string>();
        activeBranches.Clear();
        var visible = new HashSet<string>();
        void Visit(Node node, bool inherited, bool current)
        {
            path.Add(node.Id);
            var selected = inherited;
            if (branches.TryGetValue(node.Id, out var branch) && branch.Matches(path))
            {
                selected = branch.Selected;
                if (selected)
                    activeBranches.Add(node);
            }
            // 旧页与新页可能暂时同名。恢复按节点实例取值，当前可见位置仍须全树唯一。
            if (current && !visible.Add(node.Id))
                throw NodeIds.Duplicate();
            flags[node] = selected;
            var hidden = current && node.RefreshPending ? node.LoadedRoots.ToHashSet() : null;
            foreach (var child in node.Children)
                Visit(child, selected, current && hidden?.Contains(child) != true);
            path.RemoveAt(path.Count - 1);
        }
        Visit(catalog.Root, false, true);
        return flags;
    }

    /// <summary>
    /// 最终可提交状态还要排除已提交文件和临时关闭的类型，过滤不会清除手动勾选。
    /// </summary>
    public bool Picked(Node n, Dictionary<Node, bool> flags)
    {
        if (n.File is not { } file || IsSubmitted(n) || !Enabled(file))
            return false;
        if (!exceptions.TryGetValue(n.Id, out var intent))
            return flags[n];
        return intent.Selected ? intent.Matches(n) : !intent.Matches(n) && flags[n];
    }

    public bool ExplicitBranch(Node node) => activeBranches.Contains(node);
}
