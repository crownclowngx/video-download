using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using VideoDownload.Manifests;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    private string? requestedField;
    private readonly HashSet<string> editorExpanded = [];
    private string editorQuery = "";

    private (string? Id, string Field, int Caret)? lastField;
    private ScrollViewer? detailScroll;
    private void SelectNode(ManifestEditor session, string? id, string field = "标题")
    {
        session.Select(id);
        showDetail = true;
        requestedField = field;
        ScheduleSave();
        Draw();
    }

    private void EditStep(Action change, bool detail = false)
    {
        try
        {
            change();
            editorQuery = "";
            if (detail)
            {
                showDetail = true;
                requestedField = "标题";
            }
            ScheduleSave();
            Draw();
        }
        catch (InvalidDataException ex)
        {
            Draw();
            _ = Tell("无法修改目录", ex.Message);
        }
    }

    private Control EditorOutline(ManifestEditor session, Position? current, out Action rename)
    {
        var doc = session.Document;
        TextBlock? selectedCaption = null;
        var positions = doc.Outline().ToArray();
        var outline = new ItemsControl();
        var search = manifestSearch = new TextBox { Text = editorQuery, PlaceholderText = "按名称查找  Ctrl+F",
            VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(search, "查找目录名称");
        var counter = T("", 13, "SecondaryText");
        var matches = new List<Position>();
        var paths = new HashSet<ManifestNode>();
        var rows = new List<Position>();
        var parents = positions.ToDictionary(p => p.Node, p => p.Parent);
        var previous = B("", () => Jump(-1), "back", "muted", "上一个匹配");
        var next = B("", () => Jump(1), "arrow", "muted", "下一个匹配");
        var clear = B("", () => { search.Text = ""; search.Focus(); }, "close", "muted", "清空查找");
        var tools = H(1, Pad(counter, 6), previous, next, clear);
        var none = T("没有匹配的名称", 14, "SecondaryText");
        var hidden = new HashSet<string>();
        bool Searching() => !string.IsNullOrWhiteSpace(editorQuery);
        bool Expanded(ManifestNode n) => Searching() ? !hidden.Contains(n.Id) : editorExpanded.Contains(n.Id);
        void Fill(bool locate)
        {
            var searching = Searching();
            rows = [];
            int below = int.MaxValue;
            foreach (var p in positions)
            {
                if (p.Depth > below || searching && !paths.Contains(p.Node)) continue;
                rows.Add(p);
                below = Expanded(p.Node) ? int.MaxValue : p.Depth;
            }
            outline.ItemsSource = rows;
            none.IsVisible = searching && matches.Count == 0;
            var index = locate ? rows.FindIndex(p => p.Node == current?.Node) : -1;
            if (index >= 0)
                Dispatcher.UIThread.Post(() =>
                {
                    if (manifestSearch == search && index < outline.ItemCount) outline.ScrollIntoView(index);
                }, DispatcherPriority.Loaded);
        }
        void Filter(bool locate)
        {
            paths.Clear();
            hidden.Clear();
            matches.Clear();
            tools.IsVisible = Searching();
            if (Searching())
            {
                var query = editorQuery.Trim();
                foreach (var p in positions)
                    if (p.Node.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add(p);
                        for (var n = p.Node; n != null; n = parents[n])
                            if (!paths.Add(n)) break;
                    }
                var found = matches.FindIndex(p => p.Node == current?.Node);
                counter.Text = found < 0 ? $"{matches.Count} 项" : $"{found + 1}/{matches.Count}";
                previous.IsEnabled = next.IsEnabled = matches.Count > 0;
            }
            Fill(locate);
        }
        void Jump(int direction)
        {
            if (matches.Count == 0) return;
            var i = matches.FindIndex(p => p.Node == current?.Node);
            if (i < 0) i = direction > 0 ? -1 : 0;
            SelectNode(session, matches[(i + direction + matches.Count) % matches.Count].Node.Id);
        }
        search.TextChanged += (_, _) =>
        {
            if (manifestSearch != search || editorQuery == (search.Text ?? "")) return;
            editorQuery = search.Text ?? "";
            Filter(!Searching());
            if (Searching() && rows.Count > 0) outline.ScrollIntoView(0);
        };
        search.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Jump(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
            e.Handled = true;
        };
        Virtualize<Position>(outline, pos =>
        {
            var n = pos.Node;
            bool selected = current?.Node == n;
            var button = B("", () => SelectNode(session, n.Id), "", selected ? "soft" : "flat", Caption(n));
            var title = T(Caption(n), 14, selected ? "Accent" : "Text", n.Type == "group");
            if (selected) selectedCaption = title;
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Padding = new Thickness(5, 8);
            ToolTip.SetTip(button, pos.Trail);
            button.Content = Col("Auto,*", Icon(n.Type switch
            {
                "group" => "folder", "scheduled" => "clock", "link" => "link", _ => "file"
            }, selected ? "Accent" : "SecondaryText", 16), Pad(title, 8));
            Control toggle = new Border();
            if (n.Children is { Count: > 0 } && (!Searching() || n.Children.Any(paths.Contains)))
            {
                var expand = B("", () =>
                {
                    var set = Searching() ? hidden : editorExpanded;
                    if (!set.Add(n.Id)) set.Remove(n.Id);
                    Fill(false);
                }, Expanded(n) ? "down" : "chev", "muted", (Expanded(n) ? "收起 " : "展开 ") + Caption(n));
                expand.Padding = new Thickness(3);
                toggle = expand;
            }
            var row = Col("28,*", toggle, button);
            row.Margin = new Thickness((pos.Depth - 1) * 13, 0, 0, 0);
            return row;
        });
        for (var n = current?.Parent; n != null; n = parents[n]) editorExpanded.Add(n.Id);
        Filter(true);
        var outlineScroll = Scroll(outline);
        var outlineHeader = Col("*,Auto", T("课程目录", 17, "Text", true),
            H(3, B("全部收起", () =>
            {
                editorExpanded.Clear();
                editorQuery = "";
                search.Text = "";
                Filter(false);
                outlineScroll.Offset = default;
            }, "", "muted"), B("清单信息", () => SelectNode(session, null), "", current == null ? "soft" : "muted")));
        var actions = H(3, B("添加章节", () => EditStep(() => session.Add("group"), true), "plus", "outline"),
            B("添加内容", () => AddManifestContent(session), "plus", "outline"),
            B("批量粘贴", () => _ = PasteEntries(session), "", "accent"));
        var move = H(2, B("上移", () => EditStep(() => session.Reorder(-1)), "", "muted"),
            B("下移", () => EditStep(() => session.Reorder(1)), "", "muted"),
            B("移动到", () => _ = MoveEntry(session), "", "muted"),
            B("复制", () => EditStep(session.Duplicate), "", "muted"),
            B("删除", async () =>
            {
                if (await Tell("删除选中内容？", "该条目及其子项会一起移除，可通过撤销恢复。", "删除"))
                    EditStep(session.Remove);
            }, "", "error"));
        move.IsEnabled = current != null;
        var left = Rows("54,46,54,Auto,*,55", outlineHeader, Col("*,Auto", search, tools), actions, none, outlineScroll, Line(move, true));
        if (positions.Length == 0)
            outlineScroll.Content = Pad(Wrap("添加章节组织学习顺序，或直接添加资源、参考网页和排期。"), 8, 24);

        rename = () =>
        {
            if (selectedCaption != null && current != null) selectedCaption.Text = Caption(current.Node);
            if (Searching()) Filter(false);
        };
        return left;
    }

    private Control EditorPage(ManifestEditor session)
    {
        manifestSearch = null;
        var doc = session.Document;
        var current = session.Current;
        var heading = T(Caption(doc), 21, "Text", true);
        var undo = B("撤销", () => EditStep(() => session.Undo()), "", "muted");
        var redo = B("重做", () => EditStep(() => session.Undo(true)), "", "muted");
        undo.IsEnabled = session.CanUndo;
        redo.IsEnabled = session.CanRedo;
        var header = Col("Auto,*,Auto", B(narrow && showDetail ? "大纲" : LibraryBackTitle, ManifestBack, "back", "muted"),
            Pad(heading, 14), H(6, undo, redo, B(session.Draft.OriginalPath == null ? "预览与导出" : "预览与保存", () =>
            {
                SaveDraft();
                preview = true;
                readerExpanded.Clear();
                searchCollapsed.Clear();
                readerQuery = "";
                publicationFilter = 0;
                readingOffset = default;
                mainland = false;
                Draw();
            }, "arrow", "primary")));

        var left = EditorOutline(session, current, out var rename);
        var form = V(16, T(current == null ? "清单信息" : "编辑条目   /   " + Kind(current.Node), 17, "Text", true));
        var target = (Description?)current?.Node ?? doc;
        var previousOffset = detailScroll?.Offset ?? default;
        bool restore = requestedField == null && lastField is { } last && last.Id == session.Draft.Focus;
        detailScroll = null;
        void Field(string label, string? value, Action<string> set, string hint = "", bool multiline = false)
        {
            var input = new TextBox
            {
                Text = value ?? "", PlaceholderText = hint, AcceptsReturn = multiline,
                SelectionForegroundBrush = C("OnAccent"), SelectionBrush = C("Accent"),
                VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center,
                TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                MinHeight = multiline ? 86 : 38, MaxHeight = multiline ? 140 : 46,
                MaxLength = Math.Max(value?.Length ?? 0, multiline ? 16384 : 4096)
            };
            AutomationProperties.SetName(input, label);
            input.GotFocus += (_, _) => lastField = (session.Draft.Focus, label, input.CaretIndex);
            input.LostFocus += (_, _) => lastField = (current?.Node.Id, label, input.CaretIndex);
            input.TextChanging += (_, _) =>
            {
                var text = input.Text ?? "";
                session.Change(() => set(text), label);
                undo.IsEnabled = true;
                redo.IsEnabled = false;
                heading.Text = Caption(doc);
                if (label == "标题") rename();
                ScheduleSave();
            };
            if (label == requestedField)
                Dispatcher.UIThread.Post(() => { input.Focus(); input.SelectAll(); }, DispatcherPriority.Loaded);
            else if (restore && lastField is { } focus && focus.Field == label && (!narrow || showDetail))
                Dispatcher.UIThread.Post(() =>
                {
                    if (dismiss != null) return;
                    input.Focus();
                    input.CaretIndex = Math.Min(input.Text?.Length ?? 0, focus.Caret);
                }, DispatcherPriority.Loaded);
            form.Children.Add(V(6, T(label, 13, "SecondaryText"), input));
        }

        Field("标题", target.Title, s => target.Title = s);
        if (current == null)
        {
            Field("作者", doc.Author, s => doc.Author = s);
            Field("内容版本", doc.Revision, s => doc.Revision = s, "可选，例如 2026.1");
        }
        else
        {
            var node = current.Node;
            if (node.Type == "scheduled")
            {
                Field("日期", node.Date, s => node.Date = s, "YYYY-MM-DD");
                form.Children.Add(B("补充链接，转为资源", () => EditStep(() => session.Change(() =>
                {
                    node.Type = "source";
                    node.Date = null;
                })), "link", "soft"));
            }
            if (node.SupportsLinks)
            {
                Field(node.UrlLabel, node.Url, s => node.Url = string.IsNullOrWhiteSpace(s) ? null : s.Trim(),
                    node.Type == "group" ? "可选，填写课程主页或合集地址" : "https://");
                var publish = Check("已发布到 B 站", node.BilibiliPublished, value =>
                {
                    session.Change(() => node.BilibiliPublished = value);
                    undo.IsEnabled = true;
                    redo.IsEnabled = false;
                    ScheduleSave();
                });
                Field("大陆链接", node.MainlandUrl, s =>
                {
                    node.MainlandUrl = string.IsNullOrWhiteSpace(s) ? null : s.Trim();
                    if (node.Type == "group" && BilibiliAddress(node.MainlandUrl))
                        publish.IsChecked = node.BilibiliPublished = true;
                },
                    node.Type == "source" ? "可选，同一内容的另一个入口" : "可选，例如 B 站多分 P 视频或合集链接");
                if (node.Type == "group") form.Children.Add(publish);
                if (node.Type is "group" or "link")
                    form.Children.Add(Wrap("可为整门课填写一个链接，下载时再选择分集。链接不会随子条目一起下载。", size: 13));
            }
        }
        Field("导读与说明", target.DescriptionText, s => target.DescriptionText = s, "学习建议或推荐理由", true);
        Field("标签", string.Join("，", target.Tags ?? []), s => target.Tags =
            s.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
            "多个标签用逗号分隔");
        requestedField = null;
        var right = Scroll(Pad(form, narrow ? 10 : 26, 18));
        if (!narrow || showDetail)
        {
            detailScroll = right;
            if (restore) Dispatcher.UIThread.Post(() => right.Offset = previousOffset, DispatcherPriority.Loaded);
        }
        if (narrow) return Rows("72,*", Line(header), showDetail ? right : left);
        var columns = Col("360,1,*", left, new Border { Background = C("Divider") }, right);
        return Rows("76,*", Line(header), columns);
    }

    private void AddManifestContent(ManifestEditor session)
    {
        Button Option(string title, string type, string icon) => B(title, () =>
        {
            dismiss?.Invoke();
            EditStep(() => session.Add(type), true);
        }, icon, "outline");
        _ = Dialog("添加内容", V(12, Wrap("选中章节时追加到章末，选中条目时插入到其后。"),
            Option("资源入口", "source", "file"), Option("参考网页", "link", "link"),
            Option("排期", "scheduled", "clock")));
    }

    private async Task MoveEntry(ManifestEditor session)
    {
        var groups = session.Destinations().ToArray();
        var choices = new ComboBox
        {
            ItemsSource = groups.Select(g => g.Trail).Prepend("清单顶层").ToArray(),
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        if (await Dialog("移动到章节末尾", choices, "移动", "取消"))
            EditStep(() => session.Move(choices.SelectedIndex <= 0 ? null : groups[choices.SelectedIndex - 1].Node.Id));
    }

    private async Task PasteEntries(ManifestEditor session)
    {
        var text = "";
        while (true)
        {
            var input = new TextBox { AcceptsReturn = true, Height = 145, TextWrapping = TextWrapping.Wrap,
                PlaceholderText = "每行一个公开网页链接", MaxLength = 100000, Text = text };
            if (!await Dialog("批量粘贴", V(10, Wrap("按原顺序添加到当前章节末尾或选中条目之后。"), input), "核对链接", "取消")) return;
            text = input.Text ?? "";
            var seen = session.Document.Outline().Select(p => p.Node.Url).ToHashSet();
            var lines = (input.Text ?? "").Split('\n').Select((s, i) => (Url: s.Trim(), Line: i + 1))
                .Where(x => x.Url.Length > 0).ToArray();
            const int pasteLimit = 2000;
            if (lines.Length == 0 || lines.Length > pasteLimit)
            {
                await Tell("请调整内容", $"请粘贴 1 至 {pasteLimit} 行链接。");
                continue;
            }
            var candidates = lines.Select(x => (x.Url, x.Line, Valid: ManifestFormat.ValidUrl(x.Url), Duplicate: !seen.Add(x.Url))).ToList();
            var valid = candidates.Where(c => c.Valid).ToArray();
            var review = new ItemsControl { ItemsSource = candidates.Select(c => !c.Valid ? $"第 {c.Line} 行   格式无效，将跳过" :
                $"{c.Line}   {(c.Duplicate ? "重复，保留   " : "")}{c.Url}").ToList() };
            Virtualize<string>(review, s => Pad(Wrap(s), 0, 5));
            var scroll = Scroll(review);
            scroll.MaxHeight = 250;
            if (await Dialog($"可添加 {valid.Length} 项，跳过 {lines.Length - valid.Length} 项", scroll,
                valid.Length > 0 ? "确认添加" : null, "返回修改"))
            {
                EditStep(() => session.Add("source", valid.Select(c => c.Url).ToArray()));
                return;
            }
        }
    }
}
