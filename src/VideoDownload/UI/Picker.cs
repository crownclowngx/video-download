using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    private Vector treePosition,
        optionsPosition;
    private bool scrollToEntry;

    private record PickerRow(Node Node, int Depth, bool Self, bool More = false);

    // 只合并来源明确标注的唯一分组。勾选和展开状态始终绑定外层节点。
    private static Node RowContent(Node node) =>
        node is { File: null, HasMore: false, Children: [{ InlineWithParent: true, File: null } child] }
            ? child
            : node;

    private readonly HashSet<OptionGroup> advanced = [];
    private readonly Dictionary<OptionGroup, (string Node, Options Options, Availability Info)> samples = [];
    private readonly Dictionary<OptionGroup, string> editing = [];
    private string? needsLogin;
    private readonly Queue<Catalog> pending = [];
    private string remainingInput = "";

    /// <summary>
    /// 每行独立路由和解析，成功结果按输入顺序逐个确认，失败的原文留在地址框。
    /// 登录后最多自动重试一次，避免同一权限错误反复触发登录。
    /// </summary>
    private async Task Parse(string raw, IEnumerable<Output>? preferences = null, bool afterLogin = false)
    {
        var lines = raw.Split(
                ['\n', '\r'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            )
            .Distinct()
            .ToList();
        if (lines.Count == 0)
        {
            address?.Focus();
            return;
        }
        pending.Clear();
        var errors = new List<string>();
        var failed = new List<string>();
        var blocked = new List<(string Site, string Text)>();
        await Run(
            "正在解析链接…",
            async ct =>
            {
                foreach (var line in lines)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var site = sites.Match(line);
                        var catalog = await site.Resolve(line, ct);
                        pending.Enqueue(catalog);
                    }
                    catch (LoginRequired e)
                    {
                        blocked.Add((e.Site ?? sites.Match(line).Id, line));
                        failed.Add(line);
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested)
                    {
                        errors.Add(LocalData.Reason(e));
                        failed.Add(line);
                    }
                }
                ct.ThrowIfCancellationRequested();
                remainingInput = string.Join(Environment.NewLine, failed);
                if (pending.Count > 0)
                    await StartPicker(pending.Dequeue(), preferences, ct);
                if (errors.Count > 0)
                    message = string.Join("  ·  ", errors.Distinct().Take(2));
            }
        );
        if (closing)
            return;
        if (blocked.Count > 0 && selection == null && message == "" && !afterLogin)
        {
            if (await Login(blocked[0].Site))
                await Parse(raw, preferences, true);
        }
        else if (blocked.Count > 0)
        {
            message += afterLogin
                ? "当前身份仍无法访问，请检查权限或更换账号。"
                : $"  {blocked.Count} 条链接需登录，已保留在输入框。";
            Draw();
        }
    }

    /// <summary>
    /// 新建本次选择会话。再次下载的显式偏好优先，其次使用该站点上次提交的设置。
    /// </summary>
    private async Task StartPicker(Catalog catalog, IEnumerable<Output>? options, CancellationToken ct)
    {
        selection = new(catalog, settings);
        if (options != null && !selection.Restore(options))
            message = "历史中同一资源有多种输出规格，请重新确认。";
        editing.Clear();
        treePosition = optionsPosition = default;
        scrollToEntry = true;
        advanced.Clear();
        needsLogin = null;
        saveTo = settings.Directory;
        samples.Clear();
        // 沿定位节点和初始范围的祖先路径展开，不假设目标一定在第二层或第三层。
        bool Reveal(Node node)
        {
            var childHit = false;
            foreach (var child in node.Children)
                childHit |= Reveal(child);
            if (childHit)
                selection.Expanded.Add(node.Id);
            return childHit || catalog.Initial.Contains(node.Id) || node.Id == catalog.Focus;
        }
        Reveal(catalog.Root);
        if (catalog.Root.Children.Count == 1)
            selection.Expanded.Add(catalog.Root.Children[0].Id);
        await Probe(selection, ct);
    }

    /// <summary>
    /// 每个处理方和配置组只查询一个选中样本，供选择页提供规格和身份提示。
    /// 长目录其余项按需展开，提交前仍逐文件检查，样本的权限不代表整批资源。
    /// </summary>
    private async Task Probe(Selection s, CancellationToken ct)
    {
        samples.Clear();
        needsLogin = null;
        var flags = s.Effective();
        var target = s.Nodes.FirstOrDefault(n =>
            flags[n.Id] && s.NeedsLoad(n) && n.OptionalType != null && n.Children.Count > 0
        );
        if (target != null)
        {
            try
            {
                await target.Expand(ct);
            }
            catch (LoginRequired e)
            {
                needsLogin = e.Site ?? s.Catalog.Site;
            }
            catch (Exception e) when (target.OptionalType != null && !ct.IsCancellationRequested)
            {
                message =
                    $"{target.OptionalType.Label}列表暂不可用，可重试或取消此类型。{LocalData.Reason(e)}";
            }
        }
        foreach (var group in s.Plan(saveTo).Where(p => p.Output.File.Profile != null)
            .GroupBy(p => OptionGroup.For(p.Output.File)))
        {
            var sample = group.FirstOrDefault(p => p.Node.Id == editing.GetValueOrDefault(group.Key));
            if (sample.Node == null)
                sample = group.First();
            await InspectSample(s, sample.Node, sample.Output.Options, ct);
        }
    }

    private async Task InspectSample(Selection s, Node node, Options options, CancellationToken ct)
    {
        var file = node.File!;
        Availability info;
        try
        {
            info = await sites.All[file.Site].Inspect(file, options, ct);
        }
        catch (LoginRequired e)
        {
            needsLogin = e.Site ?? file.Site;
            samples.Remove(OptionGroup.For(file));
            return;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            info = new(Access.Unknown, LocalData.Reason(e));
        }
        ct.ThrowIfCancellationRequested();
        if (selection == s)
            samples[OptionGroup.For(file)] = (node.Id, options, info);
    }

    private Task LoadBranch(Selection s, Func<CancellationToken, Task> action) =>
        Run("正在读取目录…", async ct =>
        {
            try
            {
                await action(ct);
                needsLogin = null;
            }
            catch (LoginRequired e)
            {
                needsLogin = e.Site ?? s.Catalog.Site;
                throw;
            }
        });

    /// <summary>
    /// 选择器只处理通用树。标题、范围、文件类型和目录规则来自解析结果。
    /// 勾选、目录偏好和定位状态分别保存，重新渲染时不重新应用初始选择。
    /// </summary>
    private Control Picker(Selection s)
    {
        var catalog = s.Catalog;
        var plan = s.Plan(saveTo);
        var files = plan.Select(v => v.Output.File).ToList();
        var site = sites.All[catalog.Site];
        var crumb = H(
            6,
            B("", Back, "back", "muted", "返回"),
            B(titles[page], Back, "", "muted"),
            T("/", 14, "SecondaryText"),
            T("选择下载内容", 14, "Text", true)
        );
        var saved = settings.Library.Any(b => b.Source == catalog.Source);
        var store = B(
            saved ? "已在资源库" : "存入资源库",
            () =>
            {
                if (!saved)
                    settings.Library.Add(new(catalog.Title, catalog.Source, catalog.Cover));
                else
                    settings.Library.RemoveAll(b => b.Source == catalog.Source);
                queue.Save();
                Draw();
            },
            saved ? "ok" : "plus",
            saved ? "accent" : "outline"
        );
        var head = Col("*,Auto", crumb, store);
        var focused = s.Nodes.FirstOrDefault(n => n.Id == catalog.Focus);
        var stats = Selection.Counts(s.Nodes.Where(n => n.File != null).Select(n => n.File!));
        var subtitle =
            site.Name
            + "   ·   "
            + (s.Nodes.Any(n => n.HasMore && n.OptionalType == null) ? "已发现 " : "")
            + string.Join("  ", stats)
            + (focused?.Label != null ? $"   ·   链接指向 {focused.Label}" : "")
            + (pending.Count > 0 ? $"   ·   还有 {pending.Count} 条链接待选择" : "");
        var info = V(
            6,
            T(catalog.Title, compact ? 21 : 24, "Text", true),
            T(subtitle, 13, "SecondaryText")
        );
        info.VerticalAlignment = VerticalAlignment.Center;
        var path = B(saveTo, () => _ = Folder(), "folder", "outline");
        path.Content = Col("Auto,*", Icon("folder"), Pad(T(saveTo, 13), 8));
        path.MaxWidth = narrow ? 195 : 300;
        ToolTip.SetTip(path, saveTo);
        var summary = Line(
            Col("Auto,*,Auto", Cover(catalog.Cover, compact ? 96 : 119), Pad(info, 18), path)
        );
        var flags = s.Effective();
        var scopes = H(5, T("下载范围  ", 13, "SecondaryText"));
        foreach (var scope in catalog.Scopes)
            scopes.Children.Add(
                B(
                    scope.Label,
                    () =>
                    {
                        s.Select(scope.Targets);
                        Draw();
                    },
                    "",
                    s.ScopeIds?.SequenceEqual(scope.Targets) == true ? "soft" : "flat"
                )
            );
        if (catalog.Scopes.Length == 0)
            scopes.Children.Add(
                B(
                    "全部选择",
                    () =>
                    {
                        s.Select(catalog.Root.Id);
                        Draw();
                    },
                    "",
                    s.ScopeIds?.Contains(catalog.Root.Id) == true ? "soft" : "flat"
                )
            );
        scopes.Children.Add(
            B(
                "清空",
                () =>
                {
                    s.Select();
                    Draw();
                },
                "",
                "muted"
            )
        );
        var unexpanded = s.Nodes.Any(n => flags[n.Id] && s.NeedsLoad(n));
        var scopeScroll = new ScrollViewer
        {
            Content = scopes,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        var rootContent = RowContent(catalog.Root);
        var showRoot = rootContent.File != null || rootContent.HasMore;
        var expandAll = B(
            "展开全部",
            () =>
                _ = LoadBranch(s,
                    async ct =>
                    {
                        while (s.Nodes.FirstOrDefault(s.NeedsLoad) is { } branch)
                            await branch.Expand(ct);
                        s.Expanded.UnionWith(s.Nodes.Select(n => n.Id));
                    }
                ),
            "",
            "muted"
        );
        expandAll.IsVisible =
            showRoot || rootContent.Children.Any(n => n.HasMore || n.Children.Count > 0);
        var scopeBar = Line(Col("*,Auto", scopeScroll, expandAll));
        var visible = new List<PickerRow>();
        // 仅收集逻辑上展开的节点。一个分支有自身文件时，另建一行供用户单独选取该文件。
        void Flatten(Node node, int depth)
        {
            visible.Add(new(node, depth, false));
            if (!s.Expanded.Contains(node.Id))
                return;
            if (node.File != null && (node.Children.Count > 0 || node.HasMore))
                visible.Add(new(node, depth + 1, true));
            var content = RowContent(node);
            foreach (var child in content.Children)
                Flatten(child, depth + 1);
            if (s.NeedsLoad(content))
                visible.Add(new(content, depth + 1, false, true));
        }
        // 虚拟化模板只为视口附近的行创建控件。父级状态按全部可选文件汇总，不能只数屏幕内的行。
        Control Row(PickerRow item)
        {
            var (node, depth, self, more) = item;
            if (more)
                return Pad(B(node.State == LoadState.Failed ? "重试加载" : "加载更多",
                    () => _ = LoadBranch(s, node.Expand), "down", "accent"), depth * 16);
            var content = RowContent(node);
            var branch = !self && (node.HasMore || node.Children.Count > 0);
            var file = branch ? null : node.File;
            var open = s.Expanded.Contains(node.Id);
            var all = (branch ? node.Walk() : [node])
                .Where(n =>
                    n.File != null
                    && s.Enabled(n.File)
                    && !s.Submitted.Contains(n.Id)
                )
                .ToList();
            var count = all.Count(n => s.Picked(n, flags));
            bool? check =
                all.Count == 0 ? flags[node.Id] && branch
                : count == 0 ? false
                : count == all.Count ? true
                : null;
            var tick = Check(
                "",
                check,
                value =>
                {
                    s.Toggle(node, value, !branch);
                    Draw();
                }
            );
            tick.IsEnabled = all.Count != 0 || branch && node.Walk().Any(n => n.HasMore);
            tick.Width = 25;
            Avalonia.Automation.AutomationProperties.SetName(tick, node.Title);
            void Expand()
            {
                if (open)
                {
                    s.Expanded.Remove(node.Id);
                    Draw();
                    return;
                }
                if (!s.NeedsLoad(node) && (content == node || !s.NeedsLoad(content)))
                {
                    s.Expanded.Add(node.Id);
                    Draw();
                    return;
                }
                _ = LoadBranch(s,
                    async ct =>
                    {
                        if (s.NeedsLoad(node))
                            await node.Expand(ct);
                        s.Expanded.Add(node.Id);
                        // 按需加载后才能确定是否省略中间行。同一次展开直接展示文件。
                        var details = RowContent(node);
                        if (details != node && s.NeedsLoad(details))
                            await details.Expand(ct);
                    }
                );
            }
            var caret = B("", Expand, open ? "down" : "chev", "muted", open ? "折叠" : "展开");
            caret.Opacity = branch ? 1 : 0;
            caret.IsEnabled = branch;
            var current = !self && node.Id == catalog.Focus;
            var title =
                file == null
                    ? node.Title
                    : node.Title
                        + "."
                        + (
                            plan.FirstOrDefault(x => x.Node == node).Output?.Path.Split('.').Last()
                            ?? file.Extension
                        );
            var caption = B(
                title,
                () =>
                {
                    if (tick.IsEnabled)
                    {
                        s.Toggle(node, check != true, !branch);
                        Draw();
                    }
                }
            );
            caption.HorizontalContentAlignment = HorizontalAlignment.Left;
            caption.Padding = new Thickness(3, 0);
            caption.Content = T(
                title,
                branch ? 14 : 13,
                current ? "Accent" : "Text",
                depth == 0 && branch
            );
            ToolTip.SetTip(caption, title);
            var lead = H(
                3,
                caret,
                tick,
                Icon(
                    branch && content.Children.Any(n => n.File?.Media == true) ? "video"
                        : branch ? "folder"
                        : file?.Media == true ? "video"
                        : "file",
                    current ? "Accent" : "SecondaryText",
                    15
                )
            );
            if (node.Label is { Length: > 0 } label)
                lead.Children.Add(Pad(T(label, 12, "SecondaryText"), 4));
            var note = s.Submitted.Contains(node.Id)
                ? "已加入队列"
                : file?.Type
                    ?? content.Note
                    ?? node.Note
                    ?? (all.Count > 0 ? $"{count} / {all.Count}" : "");
            var trailing = H(9);
            if (current)
                trailing.Children.Add(T("当前", 12, "Accent"));
            trailing.Children.Add(T(note, 12, "SecondaryText"));
            var row = Col("Auto,*,Auto", lead, caption, Pad(trailing, 8));
            row.MinHeight =
                file != null ? 37
                : compact ? 42
                : 49;
            row.KeyDown += (_, e) =>
            {
                if (branch && (e.Key == Key.Right && !open || e.Key == Key.Left && open))
                {
                    Expand();
                    e.Handled = true;
                }
            };
            var container = new Border
            {
                Padding = new Thickness(depth * (narrow ? 15 : 24), 0, 0, 0),
                Child = row,
                Background = current ? C("AccentSurface") : Brushes.Transparent,
                CornerRadius = new CornerRadius(6),
            };
            return depth == 0 ? Line(container) : container;
        }
        if (showRoot)
            Flatten(catalog.Root, 0);
        else
        {
            foreach (var n in rootContent.Children)
                Flatten(n, 0);
            if (s.NeedsLoad(rootContent))
                visible.Add(new(rootContent, 0, false, true));
        }
        // 几百个分集也只创建可见区附近的行。控件销毁后，勾选和展开状态仍可通过节点标识恢复。
        var list = new ItemsControl { ItemsSource = visible };
        Virtualize<PickerRow>(list, Row);
        var tree = Scroll(list);
        var left = Rows(compact ? "50,*" : "64,*", scopeBar, tree);
        var options = Scroll(OptionsPanel(s, plan));
        // 左右两侧单独保留滚动位置。首次进入自动定位，手动勾选后的重绘不再强制滚回入口。
        var oldTree = treePosition;
        var oldOptions = optionsPosition;
        tree.ScrollChanged += (_, _) =>
        {
            if (TopLevel.GetTopLevel(tree) != null)
                treePosition = tree.Offset;
        };
        options.ScrollChanged += (_, _) =>
        {
            if (TopLevel.GetTopLevel(options) != null)
                optionsPosition = options.Offset;
        };
        Dispatcher.UIThread.Post(
            () =>
            {
                tree.Offset = oldTree;
                options.Offset = oldOptions;
                if (scrollToEntry && TopLevel.GetTopLevel(tree) != null)
                {
                    scrollToEntry = false;
                    var index = visible.FindIndex(item => item.Node.Id == catalog.Focus);
                    if (index > 0)
                        list.ScrollIntoView(index);
                }
            },
            DispatcherPriority.Loaded
        );
        var main = Col(
            narrow ? "*,300" : "*,34*",
            new Border { Child = left, Padding = new Thickness(0, 0, 16, 0) },
            new Border
            {
                Child = options,
                BorderThickness = new Thickness(1, 0, 0, 0),
                BorderBrush = C("Divider"),
                Padding = new Thickness(narrow ? 14 : 26, 0, 0, 0),
            }
        );
        main.ColumnDefinitions[0].Width = new GridLength(66, GridUnitType.Star);
        main.ColumnDefinitions[1].MaxWidth = 405;
        main.ColumnDefinitions[1].MinWidth = 300;
        var units = Selection.Counts(files);
        var types = string.Join(
            "   ",
            files.GroupBy(f => f.Kind).Select(g => $"{g.First().Type} {g.Count()}")
        );
        var submit = B(
            unexpanded ? "核对所选文件" : "加入队列",
            () => _ = Submit(s),
            "",
            "primary"
        );
        submit.IsEnabled = files.Count > 0 || unexpanded;
        submit.MinWidth = 132;
        var actions = H(9, B("取消", Back, "", "outline"), submit);
        if (pending.Count > 0)
            actions.Children.Insert(
                0,
                B(
                    "下一条",
                    () => _ = Run("正在读取…", ct => StartPicker(pending.Dequeue(), null, ct))
                )
            );
        var totals = string.Join("、", units);
        var counts = T(
            (unexpanded ? "已发现 " : "已选 ")
                + (totals == "" ? "" : totals + "  ·  ")
                + $"{files.Count} 个文件     "
                + types,
            14,
            "Text",
            true
        );
        return Rows(
            compact ? "45,76,Auto,*,62" : "55,96,Auto,*,68",
            head,
            summary,
            Notice(),
            main,
            Line(Col("*,Auto", counts, actions), true)
        );
    }
}
