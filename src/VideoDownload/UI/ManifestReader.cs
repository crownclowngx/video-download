using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using VideoDownload.Infrastructure;
using VideoDownload.Manifests;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    private readonly HashSet<string> readerExpanded = [], searchCollapsed = [];
    private List<ManifestNode>? nativePath;
    private int publicationFilter;
    private bool FilteringReader => readerQuery.Length > 0 || publicationFilter != 0;

    private static bool BilibiliAddress(string? value)
    {
        if (!ManifestFormat.ValidUrl(value)) return false;
        var host = new Uri(value!).Host;
        return host is "bilibili.com" or "b23.tv" || host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase);
    }


    private async Task DownloadFromReader(ShelfEntry entry, Position target, InputRequest? direct = null)
    {
        if (busy != null || entry.IsDraft || openedManifest != entry) return;
        nativePath = null;
        if (direct != null || target.Node.Type == "source")
        {
            InputRequest[] requests = direct != null ? [direct] : inputs.Prepare(target.Node.Address(mainland)!);
            if (direct != null || requests is not [{ Source.Site: { } id }] ||
                sites.All[id] is not IManifestFileSource source || source.DescribeFile(requests[0].Source.Input) == null)
            {
                var parents = entry.Document.Outline().ToDictionary(p => p.Node, p => p.Parent);
                nativePath = [];
                if (target.Node.Type == "group") nativePath.Add(target.Node);
                for (var n = target.Parent; n != null; n = parents[n]) nativePath.Add(n);
                await Parse(requests, false);
                return;
            }
        }
        await Parse([ManifestDownloads.Request(entry, target.Node, mainland)], false);
    }

    private static string Kind(ManifestNode node) => node.Type switch
    {
        "group" => "章节", "source" => "资源", "scheduled" => "排期", "link" => "参考网页", _ => "暂不支持"
    };

    private static string Caption(Description item) => string.IsNullOrWhiteSpace(item.Title) ? "未命名" : item.Title;

    private Control ReaderPage(ShelfEntry entry)
    {
        var doc = entry.Document;
        var positions = doc.Outline().ToArray();
        var actions = H(8);
        var readOnly = manifests.IsReadOnly(entry) || showRecommended && !mySubscriptions && !entry.IsDraft;
        var editable = !entry.IsDraft && !readOnly && doc.CanEdit;
        var quickEdit = editable && entry.Working == null && entry.Error == null;
        if (editor is { } session)
        {
            var issues = ManifestFormat.Issues(doc).ToArray();
            if (issues.Length > 0) actions.Children.Add(B($"查看问题 {issues.Length}", () => ShowProblems(session), "alert", "error"));
            if (session.Draft.OriginalPath != null)
            {
                actions.Children.Add(B("另存为", () => _ = ExportManifest(), "file", "outline"));
                actions.Children.Add(B("保存到原文件", () => _ = SaveOriginal(), "ok", "primary"));
            }
            else actions.Children.Add(B("导出清单文件", () => _ = ExportManifest(), "file", "primary"));
        }
        else if (readOnly)
        {
            actions.Children.Add(T("推荐清单 · 只读", 13, "SecondaryText"));
            actions.Children.Add(B("另存为本地清单", () => _ = SaveLocalCopy(entry), "file", "outline"));
        }
        else if (editable)
            actions.Children.Add(B(entry.Working == null ? "编辑" : "继续编辑", () =>
            {
                try { EditManifest(manifests.Edit(entry)); }
                catch (Exception ex) when (ManifestLibrary.FileProblem(ex)) { _ = Tell("无法编辑", LocalData.Reason(ex)); }
            }, "plus", "primary"));
        else actions.Children.Add(T("包含未知字段或节点，仅可阅读", 13, "SecondaryText"));
        var header = Col("Auto,*,Auto", B(preview ? "返回编辑" : LibraryBackTitle, ManifestBack, "back", "muted"),
            Pad(T(Caption(doc), 22, "Text", true), 14), actions);

        var counts = new Dictionary<ManifestNode, int>();
        foreach (var p in positions.Reverse())
        {
            counts.TryAdd(p.Node, p.Node.Type == "source" ? 1 : 0);
            if (p.Parent != null)
                counts[p.Parent] = counts.GetValueOrDefault(p.Parent) + counts[p.Node];
        }
        var list = new ItemsControl();
        var empty = T("没有匹配的条目", 14, "SecondaryText");
        var details = V(7);
        bool Open(ManifestNode n) => !FilteringReader
            ? readerExpanded.Contains(n.Id) : !searchCollapsed.Contains(n.Id);
        Virtualize<Position>(list, p => ReaderRow(entry, p, counts[p.Node], Open(p.Node), quickEdit, () =>
        {
            var set = !FilteringReader ? readerExpanded : searchCollapsed;
            if (!set.Add(p.Node.Id)) set.Remove(p.Node.Id);
            Filter();
        }));
        void Filter()
        {
            details.IsVisible = !FilteringReader;
            // 搜索临时展开命中路径，清空后恢复原来的浏览状态。
            HashSet<ManifestNode>? hits = null;
            if (FilteringReader)
            {
                hits = [];
                foreach (var p in positions)
                {
                    bool status = publicationFilter == 0 || p.Node.Type == "group" &&
                        p.Node.BilibiliPublished == (publicationFilter == 1);
                    if (status && (readerQuery.Length == 0 || p.Node.Matches(readerQuery)) ||
                        publicationFilter == 0 && p.Parent != null && hits.Contains(p.Parent))
                        hits.Add(p.Node);
                }
                foreach (var p in positions.Reverse())
                    if (p.Parent != null && hits.Contains(p.Node)) hits.Add(p.Parent);
            }
            var rows = new List<Position>();
            var hiddenBelow = int.MaxValue;
            foreach (var p in positions)
            {
                if (p.Depth > hiddenBelow || hits != null && !hits.Contains(p.Node)) continue;
                rows.Add(p);
                hiddenBelow = Open(p.Node) ? int.MaxValue : p.Depth;
            }
            list.ItemsSource = rows;
            empty.IsVisible = rows.Count == 0;
        }
        manifestSearch = new TextBox { Width = narrow ? 175 : 225, VerticalAlignment = VerticalAlignment.Center,
            PlaceholderText = "搜索章节、标签或导读", Text = readerQuery };
        var search = manifestSearch;
        search.TextChanged += (_, _) =>
        {
            if (manifestSearch != search || readerQuery == (search.Text ?? "")) return;
            readerQuery = search.Text ?? "";
            searchCollapsed.Clear();
            Filter();
            if (list.ItemCount != 0) list.ScrollIntoView(0);
        };
        var statusFilter = new ComboBox
        {
            ItemsSource = new[] { "全部状态", "B 站已发布", "B 站未发布" }, SelectedIndex = publicationFilter,
            IsVisible = positions.Any(p => p.Node.Type == "group"), VerticalAlignment = VerticalAlignment.Center
        };
        Avalonia.Automation.AutomationProperties.SetName(statusFilter, "B 站发布状态");
        statusFilter.SelectionChanged += (_, _) =>
        {
            if (statusFilter.SelectedIndex < 0 || manifestSearch != search) return;
            publicationFilter = statusFilter.SelectedIndex;
            searchCollapsed.Clear();
            Filter();
            if (list.ItemCount != 0) list.ScrollIntoView(0);
        };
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
        source.IsVisible = alternatives != 0;
        var summary = $"{doc.Items.Count} 个顶层条目   ·   {resourceCount:N0} 个资源";
        if (alternatives > 0) summary += $"   ·   {alternatives} 个大陆入口";
        var origin = preview ? "读者预览" : "本地清单";
        var check = "未联网检查";
        if (!preview && subscriptions != null && Subscriptions.IsSubscribed(entry))
        {
            origin = "订阅清单   ·   " + SubscriptionStatus(entry, subscriptions.For(entry));
            check = "资源未联网检查";
        }
        details.Children.Add(T(string.Join("   ·   ", new[] { origin,
            doc.Author, doc.Revision, doc.Tags == null ? null : string.Join("  ", doc.Tags), check }
            .Where(s => !string.IsNullOrWhiteSpace(s))), 13, "SecondaryText"));
        AddDescription(details, doc.DescriptionText, doc.Title, "reader", entry.Key.ToString());
        details.Margin = new Thickness(0, 14);
        var body = Rows("Auto,Auto,*", details, empty, list);
        var scroll = Scroll(body);
        var offset = readingOffset;
        scroll.ScrollChanged += (_, _) =>
        {
            if (manifestSearch == search) readingOffset = scroll.Offset;
        };
        Avalonia.Threading.Dispatcher.UIThread.Post(() => scroll.Offset = offset, Avalonia.Threading.DispatcherPriority.Loaded);
        return Rows("76,60,Auto,*", Line(header), Line(Col("*,Auto,Auto", T(summary, 14, "Text", true), Pad(source, 12), H(8, statusFilter, search))),
            preview ? new Border() : Notice(), scroll);
    }

    private Control ReaderRow(ShelfEntry entry, Position position, int count, bool open, bool quickEdit, Action toggle)
    {
        var n = position.Node;
        var group = n.Type == "group";
        var meta = n.Type switch
        {
            "scheduled" => "排期   ·   " + n.Date,
            "source" => mainland && n.HasAlternative ? "大陆入口" : "原版",
            _ => Kind(n)
        };
        var title = T(Caption(n), group ? 16 : 15, "Text", group);
        title.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        title.MaxLines = open ? 0 : 2;
        ToolTip.SetTip(title, n.Title);
        Control heading = title;
        if (group)
        {
            var expand = B("", toggle, "", "flat", (open ? "收起 " : "展开 ") + Caption(n));
            expand.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            expand.HorizontalAlignment = HorizontalAlignment.Stretch;
            expand.Padding = new Thickness(0);
            expand.Content = Col("Auto,Auto,*", Icon(open ? "down" : "chev", "SecondaryText", 15),
                Pad(Icon("folder", "Accent"), 10), title);
            heading = expand;
        }
        var actions = H(12);
        actions.Margin = new Thickness(16, 0, 0, 0);
        var linkCount = (n.Url == null ? 0 : 1) + (n.HasAlternative ? 1 : 0);
        var groupMeta = linkCount > 0 ? $"{linkCount} 个链接   ·   {count:N0} 个资源" : $"{count:N0} 个资源";
        if (group)
        {
            var status = n.BilibiliPublished ? "B 站已发布" : "B 站未发布";
            if (quickEdit)
                actions.Children.Add(B(status, () => _ = EditPublication(entry, n), "",
                    n.BilibiliPublished ? "soft" : "outline", "编辑发布信息 " + n.Title));
            else actions.Children.Add(T(status, 13, n.BilibiliPublished ? "Accent" : "SecondaryText"));
        }
        actions.Children.Add(T(group ? groupMeta : meta, 13, "SecondaryText"));
        if (!entry.IsDraft && count > 0 && (group || n.Type == "source"))
        {
            var label = !group ? "下载" : FilteringReader ? "下载完整列表" : "下载列表";
            var button = B(label, () => _ = DownloadFromReader(entry, position), "queue", "soft");
            Avalonia.Automation.AutomationProperties.SetName(button, label + " " + n.Title);
            ToolTip.SetTip(button, group ? $"选择此目录下的全部 {count} 个资源或部分文件" : "选择下载内容");
            actions.Children.Add(button);
        }
        var row = V(5, Col("*,Auto", heading, actions));
        AddDescription(row, n.DescriptionText, Caption(n), "reader", entry.Key.ToString(), n.Id);
        if ((!group || open) && n.Tags is { Count: > 0 })
            row.Children.Add(Wrap(string.Join("   ·   ", n.Tags), "SecondaryText", 13));
        if (n.Type == "link" || group && open)
        {
            // 两条课程链接可分别打开，大陆优先只调整展示顺序，不改动章节内的文件。
            foreach (var alternative in new[] { mainland, !mainland })
            {
                var url = alternative ? n.MainlandUrl : n.Url;
                if (!string.IsNullOrWhiteSpace(url))
                    row.Children.Add(ReaderLink(entry, position, alternative ? "大陆链接" : n.UrlLabel, url));
            }
        }
        if (n.Type == "source" && n.Address(mainland) is { } address)
            row.Children.Add(LinkText(address));
        var block = Pad(row, 12, group ? 8 : 10);
        block.Margin = new Thickness((position.Depth - 1) * (narrow ? 14 : 22), 0, 0, 0);
        if (group) block.Background = C("Surface");
        return Line(block);
    }

    private async Task EditPublication(ShelfEntry entry, ManifestNode node)
    {
        var address = new TextBox { Text = node.MainlandUrl, PlaceholderText = "可选，填写 B 站视频或合集地址" };
        Avalonia.Automation.AutomationProperties.SetName(address, "大陆链接");
        var published = new CheckBox { Content = "已发布到 B 站", IsChecked = node.BilibiliPublished };
        var error = T("", 13, "Error");
        address.TextChanging += (_, _) =>
        {
            error.Text = "";
            if (BilibiliAddress(address.Text?.Trim())) published.IsChecked = true;
        };
        var version = entry.LastHash;
        var fields = V(10, Wrap(node.Title, "Text"), T("大陆链接"), address,
            published, Wrap("保存将直接写回原文件。取消勾选会保留链接。"), error);
        while (true)
        {
            var panel = new Border { Child = fields };
            if (!await Dialog("编辑发布信息", panel, "保存", "取消")) return;
            var url = string.IsNullOrWhiteSpace(address.Text) ? null : address.Text.Trim();
            if (url != null && !ManifestFormat.ValidUrl(url))
            {
                panel.Child = null;
                error.Text = "请填写有效的公开网页链接。";
                continue;
            }
            try
            {
                if (entry.Working != null || entry.LastHash != version)
                    throw new IOException("清单已有变化或正在编辑，请刷新后再试。");
                if (url == node.MainlandUrl && published.IsChecked == node.BilibiliPublished) return;
                var draft = manifests.Edit(entry);
                var target = draft.Document.Outline().Single(p => p.Node.Id == node.Id).Node;
                target.MainlandUrl = url;
                target.BilibiliPublished = published.IsChecked == true;
                draft.Changed = true;
                manifests.SaveOriginal(draft);
                Draw();
                return;
            }
            catch (Exception ex) when (ManifestLibrary.FileProblem(ex))
            {
                await Tell("未能保存发布信息", LocalData.Reason(ex));
                return;
            }
        }
    }

    private async Task SaveLocalCopy(ShelfEntry entry)
    {
        try
        {
            var selected = await StorageProvider.SaveFilePickerAsync(new()
            {
                Title = "另存为本地清单", SuggestedFileName = Path.GetFileName(entry.Source),
                DefaultExtension = "json", FileTypeChoices = [JsonFile]
            });
            if (selected?.TryGetLocalPath() is not { } path || openedManifest != entry) return;
            if (manifests.ExistingHash(path) != null)
            {
                await Tell("请选择新文件", "另存清单需要一个未被占用的文件名。");
                return;
            }
            manifests.Export(new ShelfEntry { Document = entry.Document }, path, null);
            showRecommended = false;
            ReadManifest(manifests.Open(path), false);
        }
        catch (Exception ex) when (ManifestLibrary.FileProblem(ex))
        {
            await Tell("未能另存清单", LocalData.Reason(ex));
        }
    }

    private static Control LinkText(string address) => ManifestFormat.ValidUrl(address)
        ? new SelectableTextBlock { Text = address, FontSize = 13, Foreground = C("SecondaryText"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center }
        : T("链接待修正", 13, "Error");

    private Control ReaderLink(ShelfEntry entry, Position position, string label, string url)
    {
        var actions = H(6);
        if (!entry.IsDraft && ManifestFormat.ValidUrl(url))
        {
            actions.Children.Add(B("打开网页", async () =>
            {
                try { if (await Launcher.LaunchUriAsync(new Uri(url))) return; }
                catch (Exception) { }
                await Tell("无法打开网页", "请复制链接到浏览器中打开。");
            }, "link", "muted"));
            if (inputs.Prepare(url) is [{ Source.Site: not null } request])
            {
                var download = B("从链接下载", () => _ = DownloadFromReader(entry, position, request), "queue", "soft");
                Avalonia.Automation.AutomationProperties.SetName(download, $"从{label}下载 {position.Node.Title}");
                ToolTip.SetTip(download, "打开站点选择器，单独选择该链接的内容");
                actions.Children.Add(download);
            }
        }
        return Col("Auto,*,Auto", T(label, 13, "Accent"), Pad(LinkText(url), 12), actions);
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
                editorQuery = "";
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
