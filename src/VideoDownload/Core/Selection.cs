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
    public HashSet<string> Submitted { get; } = [];
    public bool Numbered { get; set; } = true;
    private readonly Dictionary<TypeKey, bool> enabled = [];
    private readonly Dictionary<OptionGroup, Options> grouped = [];
    private readonly Dictionary<string, Options?> overrides = [];
    private readonly Dictionary<(string Site, string Key), Options> history = [];
    private readonly Dictionary<(string Site, string Key, Options Options), string> verified = [];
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
            var effective = profile.Effective(candidate);
            if (profile.Supports(effective))
                return grouped[group] = effective;
        }
        return grouped[group] = profile.Defaults;
    }

    public void SetBatch(Resource file, Options value) => grouped[OptionGroup.For(file)] = value;

    // null 是显式恢复统一设置，避免下一次预览再次套用历史值。
    public void Override(Node node, Options? value) => overrides[node.Id] = value;

    private Options? Individual(Node node) => overrides.TryGetValue(node.Id, out var value)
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

    public void Remember(IEnumerable<Output> submitted)
    {
        foreach (var file in submitted.Select(o => o.File).Where(f => f.Profile != null)
            .DistinctBy(OptionGroup.For))
            preferences.ProfilePreferences[OptionGroup.For(file).PreferenceKey] = Batch(file);
    }

    internal void ConfirmExtension(Resource file, Options options, string extension) =>
        verified[(file.Site, file.Key, options)] = extension;

    public string[]? ScopeIds { get; private set; } = catalog.Initial;
    private readonly Dictionary<string, bool> branches = catalog.Initial.ToDictionary(
        id => id,
        _ => true
    );
    private readonly Dictionary<string, bool> exceptions = [];
    public IEnumerable<Node> Nodes => Catalog.Root.Walk();

    /// <summary>
    /// 切换快捷范围时替换选择并清除局部例外。类型开关、目录偏好和已提交记录继续保留。
    /// </summary>
    public void Select(params string[] targets)
    {
        ScopeIds = targets;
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
        if (self)
        {
            exceptions[node.Id] = value;
            return;
        }
        foreach (var item in node.Walk())
        {
            exceptions.Remove(item.Id);
            branches.Remove(item.Id);
        }
        branches[node.Id] = value;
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
        && !Submitted.Contains(n.Id)
        && Enabled(file)
        && exceptions.GetValueOrDefault(n.Id, flags[n.Id]);

    /// <summary>
    /// 只有明确标记为可选类型的加载器才能按类型跳过，普通目录始终需要展开核对。
    /// </summary>
    public bool NeedsLoad(Node n) =>
        n.HasMore && (n.OptionalTypes.Length == 0 || n.OptionalTypes.Any(hint => Enabled(hint.Key, hint.Enabled)));

    /// <summary>
    /// 每批结果可能增加新的待展开分支，持续检查到已选范围完整。
    /// 任何无法解析的分支都会阻止本次核对完成，避免悄悄提交残缺的清单。
    /// </summary>
    public async Task ResolveSelected(CancellationToken token)
    {
        while (true)
        {
            var flags = Effective();
            var next = Nodes.FirstOrDefault(n => NeedsLoad(n) && flags[n.Id]
                && (!n.LoadOnlyOnDemand || branches.GetValueOrDefault(n.Id)));
            if (next == null)
                return;
            await next.Expand(token);
        }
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
            foreach (var child in node.Children)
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
