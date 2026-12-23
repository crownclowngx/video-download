namespace VideoDownload.Core;

/// <summary>管理本次选择的批量偏好、单文件意图和已核对后缀，生成预览与预检共用的成品路径。</summary>
internal sealed class OutputPlanner(IOutputPreferences preferences)
{
    private readonly Dictionary<OptionGroup, Options> grouped = [];
    private readonly Dictionary<(string Node, ResourceRef File), OutputIntent?> overrides = [];
    private readonly Dictionary<ResourceRef, OutputIntent> history = [];
    private readonly Dictionary<(ResourceRef File, Options Options, string? Scope), string> verified = [];

    public void InvalidateExtensions() => verified.Clear();

    private static (ResourceRef File, Options Options, string? Scope) Key(Resource file, Options options) =>
        (file.Reference, options, OptionGroup.Scope(file, options));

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
        overrides[SelectionState.Position(node)] = value == null ? null
            : OutputIntent.For(file, value, verified.GetValueOrDefault(Key(file, value)));
    }

    private OutputIntent? Individual(Node node) => overrides.TryGetValue(SelectionState.Position(node), out var value)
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

    public void Remember(IEnumerable<Node> submitted, Dictionary<string, Options>? target = null)
    {
        foreach (var file in submitted.Select(n => n.File!).Where(f => f.Profile != null)
            .DistinctBy(OptionGroup.For))
            (target ?? preferences.ProfilePreferences)[OptionGroup.For(file).PreferenceKey] = file.Profile!.Effective(Batch(file));
    }

    internal void ConfirmExtension(Resource file, Options options, string extension) =>
        verified[Key(file, options)] = extension;

    /// <summary>
    /// 预览与提交共用这一次路径推导。递归时只传递启用的目录和最近的原始序号。
    /// 同一正文下的多个文件继承同一编号。改变目录规则不会修改原树，也不会创建磁盘文件。
    /// </summary>
    public List<(Node Node, Output Output)> Plan(string directory, Node root, SelectionState state,
        HashSet<string> folders, bool numbered)
    {
        var flags = state.Effective();
        var outputs = new List<(Node, Output)>();
        void Visit(Node node, string path, string? number)
        {
            if (node.Folder != null && folders.Contains(node.Folder))
                path = Path.Combine(path, Safe(node.Title));
            number = node.Number ?? number;
            if (node.File is { } file && state.Picked(node, flags))
            {
                var alreadyNumbered =
                    number != null
                    && System.Text.RegularExpressions.Regex.IsMatch(
                        node.Title,
                        "^" + System.Text.RegularExpressions.Regex.Escape(number) + @"[\s._-]"
                    );
                var prefix = numbered && number != null && !alreadyNumbered ? number + " " : "";
                var options = For(node);
                var key = Key(file, options);
                var ext = verified.GetValueOrDefault(key)
                    ?? file.Profile?.Choice(options)?.Extension ?? file.Extension;
                // 无效后缀只在预览中使用安全占位，预检会明确拒绝。
                if (!OutputProfile.ValidExtension(ext))
                    ext = "invalid";
                var name = Safe(prefix + node.Title) + "." + ext;
                outputs.Add(
                    (node, new Output(file.Reference, Path.Combine(path, name), options)
                        { OptionScope = key.Scope })
                );
            }
            foreach (var child in node.CurrentChildren)
                Visit(child, path, number);
        }
        Visit(root, directory, null);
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
