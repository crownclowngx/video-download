using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using VideoDownload.Manifests;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    private static string Kind(ManifestNode node) => node.Type switch
    {
        "group" => "章节", "source" => "资源", "scheduled" => "排期", "link" => "参考网页", _ => "暂不支持"
    };

    private static string Caption(Description item) => string.IsNullOrWhiteSpace(item.Title) ? "未命名" : item.Title;

    private Control ReaderPage(ShelfEntry entry)
    {
        var doc = entry.Document;
        var positions = doc.Outline().ToArray();
        var issues = ManifestFormat.Issues(doc).ToArray();
        var actions = H(8);
        if (editor is { } session)
        {
            if (issues.Length > 0) actions.Children.Add(B($"查看问题 {issues.Length}", () => ShowProblems(session), "alert", "error"));
            actions.Children.Add(B("导出清单文件", () => _ = ExportManifest(), "file", "primary"));
        }
        else if (doc.CanEdit)
            actions.Children.Add(B("编辑副本", () =>
            {
                try { EditManifest(manifests.Create(entry)); }
                catch (Exception ex) when (ManifestLibrary.FileProblem(ex)) { _ = Tell("无法创建副本", LocalData.Reason(ex)); }
            }, "plus", "primary"));
        else actions.Children.Add(T("包含未知字段或节点，仅可阅读", 13, "SecondaryText"));
        var header = Col("Auto,*,Auto", B(preview ? "返回编辑" : "资源库", ManifestBack, "back", "muted"),
            Pad(T(Caption(doc), 22, "Text", true), 14), actions);

        var list = new ItemsControl();
        Virtualize<Position>(list, ReaderRow);
        var empty = T("没有匹配的条目", 14, "SecondaryText");
        void Filter()
        {
            var rows = positions.Where(p => p.Node.Matches(readerQuery) ||
                p.Trail.Contains(readerQuery, StringComparison.OrdinalIgnoreCase)).ToArray();
            list.ItemsSource = rows;
            empty.IsVisible = rows.Length == 0;
        }
        manifestSearch = new TextBox { Width = narrow ? 175 : 225, VerticalAlignment = VerticalAlignment.Center,
            PlaceholderText = "搜索章节、标签或导读", Text = readerQuery };
        var search = manifestSearch;
        search.TextChanged += (_, _) => { if (manifestSearch == search) { readerQuery = search.Text ?? ""; Filter(); } };
        Filter();
        var source = H(3);
        foreach (var alternative in new[] { false, true })
            source.Children.Add(B(alternative ? "大陆优先" : "原版", () =>
            {
                mainland = alternative;
                Draw();
            }, "", mainland == alternative ? "soft" : "muted"));
        var resourceCount = positions.Count(p => p.Node.Type == "source");
        var alternatives = positions.Count(p => p.Node.HasAlternative);
        var summary = $"{resourceCount} 个资源   ·   {alternatives} 个大陆入口   ·   {positions.Count(p => p.Node.Type == "scheduled")} 个排期";
        var details = V(7, T(string.Join("   ·   ", new[] { preview ? "读者预览" : "本地清单",
            doc.Author, doc.Revision, doc.Tags == null ? null : string.Join("  ", doc.Tags), "未联网检查" }
            .Where(s => !string.IsNullOrWhiteSpace(s))), 13, "SecondaryText"));
        if (!string.IsNullOrWhiteSpace(doc.DescriptionText)) details.Children.Add(Wrap(doc.DescriptionText, "Text"));
        var body = Rows("Auto,Auto,*", Pad(details, 0, 14), empty, list);
        var scroll = Scroll(body);
        var offset = readingOffset;
        scroll.ScrollChanged += (_, _) =>
        {
            if (manifestSearch == search) readingOffset = scroll.Offset;
        };
        Avalonia.Threading.Dispatcher.UIThread.Post(() => scroll.Offset = offset, Avalonia.Threading.DispatcherPriority.Loaded);
        return Rows("76,60,*", Line(header), Line(Col("*,Auto,Auto", T(summary, 14, "Text", true), Pad(source, 12), search)), scroll);
    }

    private Control ReaderRow(Position position)
    {
        var n = position.Node;
        var group = n.Type == "group";
        var address = n.Address(mainland);
        var meta = n.Type switch
        {
            "scheduled" => "排期   ·   " + n.Date,
            "source" => mainland && n.HasAlternative ? "大陆入口" : "原版",
            _ => Kind(n)
        };
        var row = V(5, Col("*,Auto", T(Caption(n), group ? 17 : 15, "Text", group),
            T(meta, 13, group || mainland && n.HasAlternative ? "Accent" : "SecondaryText")));
        if (readerQuery.Length > 0 && position.Parent != null)
            row.Children.Add(T(position.Trail, 12, "SecondaryText"));
        if (n.DescriptionText?.Length > 0) row.Children.Add(Wrap(n.DescriptionText));
        if (n.Tags is { Count: > 0 }) row.Children.Add(T(string.Join("   ·   ", n.Tags), 13, "SecondaryText"));
        if (address != null)
            row.Children.Add(ManifestFormat.ValidUrl(address)
                ? new SelectableTextBlock { Text = address, FontSize = 13, Foreground = C("SecondaryText"),
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap }
                : T("链接待修正", 13, "Error"));
        var block = Pad(row, 10, 12);
        block.Margin = new Thickness((position.Depth - 1) * 18, 0, 0, 0);
        if (group) block.Background = C("Surface");
        return Line(block);
    }

    private void ShowProblems(ManifestEditor session)
    {
        var doc = session.Document;
        var labels = doc.Outline().ToDictionary(p => p.Node.Id, p => p.Trail);
        var problems = new ItemsControl { ItemsSource = ManifestFormat.Issues(doc).ToList() };
        Virtualize<Problem>(problems, problem =>
        {
            var title = problem.NodeId == null ? "清单信息" : labels[problem.NodeId];
            var go = B("定位", () =>
            {
                dismiss?.Invoke();
                preview = false;
                SelectNode(session, problem.NodeId, problem.Field);
            }, "arrow", "accent");
            return Line(Pad(Col("*,Auto", V(5, T($"{title}  /  {problem.Field}", 14, "Text", true),
                Wrap(problem.Message)), go), 0, 9));
        });
        var scroll = Scroll(problems);
        scroll.MaxHeight = 320;
        _ = Dialog("导出前请修正", scroll);
    }
}
