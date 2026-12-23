using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using VideoDownload.Manifests;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    private readonly RecommendedCourses? recommendations;
    private bool showRecommended;
    private int courseFilter;
    private string courseQuery = "", courseNotice = "";
    private TextBox? courseSearch;
    private Vector courseOffset;
    private static string ShortVersion(Edition version) => version.Revision[..Math.Min(8, version.Revision.Length)];

    private async Task ShowRecommendations()
    {
        mySubscriptions = false;
        showRecommended = true;
        message = "";
        Draw();
        if (recommendations!.Index == null) await CheckCourses();
    }

    private async Task CheckCourses()
    {
        var catalog = recommendations!;
        var known = catalog.Index?.Items.Select(i => i.Address).ToHashSet();
        courseNotice = "";
        var checkedIndex = false;
        await Run("正在检查课程清单…", async ct =>
        {
            await catalog.Check(ct);
            checkedIndex = true;
        });
        if (closing || !checkedIndex) return;
        if (message.Length == 0 && catalog.Index is { } index)
        {
            var n = catalog.Rows().Count(r => r.Changed);
            var added = known == null ? 0 : index.Items.Count(i => !known.Contains(i.Address));
            courseNotice = added > 0 ? $"新增 {added} 份清单，{n} 份可更新" :
                n == 0 ? "未发现可用更新" : $"{n} 份清单可更新";
            Draw();
        }
    }

    private static Control CourseCover()
    {
        var canvas = new Canvas { Width = 120, Height = 68 };
        var stroke = new SolidColorBrush(Color.Parse("#77e1ed"));
        for (int i = 0; i < 17; i++)
        {
            var shape = new Avalonia.Controls.Shapes.Ellipse
            {
                Width = 74 + 1.8 * i, Height = 13 + 1.6 * i, Stroke = stroke, StrokeThickness = .85,
                Opacity = .38 + i * .035, RenderTransform = new RotateTransform(i * 7 - 78)
            };
            Canvas.SetLeft(shape, 60 - shape.Width / 2);
            Canvas.SetTop(shape, 34 - shape.Height / 2);
            canvas.Children.Add(shape);
        }
        var center = new Avalonia.Controls.Shapes.Ellipse
            { Width = 10, Height = 10, Fill = new SolidColorBrush(Color.Parse("#e1ffae")) };
        Canvas.SetLeft(center, 55);
        Canvas.SetTop(center, 29);
        canvas.Children.Add(center);
        return new Border { Background = new SolidColorBrush(Color.Parse("#112d48")), CornerRadius = new(8),
            ClipToBounds = true, Child = canvas, VerticalAlignment = VerticalAlignment.Center };
    }

    private Control RecommendedPage()
    {
        var index = recommendations!.Index;
        var all = recommendations.Rows().ToArray();
        var updates = all.Where(r => r.Changed && r.Entry is
            { Modified: false, Working: null, Error: null, Installed.Pinned: false }).ToArray();
        var actions = H(8);
        if (subscriptions != null) actions.Children.Add(B("我的订阅", ShowSubscriptions, "", "muted"));
        actions.Children.Add(B("检查更新", () => _ = CheckCourses(), "retry", updates.Length == 0 ? "primary" : "outline"));
        if (updates.Length > 0) actions.Children.Add(B($"全部更新（{updates.Length}）", () =>
            _ = UpdateAll(updates.Select(row => (row.Catalog, row.Item)).ToArray()), "", "primary"));
        var title = V(5, T("推荐课程库", 23, "Text", true), T("下载清单后可离线浏览，视频和课件按需下载。", 13, "SecondaryText"));
        title.VerticalAlignment = VerticalAlignment.Center;
        var header = Col("Auto,*,Auto", B("", () => Navigate(2), "back", "muted", "返回资源库"), Pad(title, 10), actions);
        var tabs = H(5);
        var list = V(0);
        var scroll = Scroll(list);
        var offset = courseOffset;
        var search = courseSearch = new TextBox { Text = courseQuery, Width = narrow ? 190 : 242,
            PlaceholderText = "搜索课程、主题或来源", VerticalAlignment = VerticalAlignment.Center };
        scroll.ScrollChanged += (_, _) => { if (courseSearch == search) courseOffset = scroll.Offset; };
        void Fill()
        {
            list.Children.Clear();
            tabs.Children.Clear();
            var matches = all.Where(row => row.Matches(courseQuery)).ToArray();
            CourseRow[][] groups = [matches, matches.Where(r => r.Entry != null).ToArray(),
                matches.Where(r => r.Changed).ToArray()];
            string[] names = ["全部", "已下载", "可更新"];
            for (var i = 0; i < groups.Length; i++)
            {
                var tab = i;
                tabs.Children.Add(B($"{names[i]}  {groups[i].Length}", () =>
                {
                    courseFilter = tab;
                    scroll.Offset = default;
                    Fill();
                }, "", courseFilter == i ? "soft" : "muted"));
            }
            foreach (var (catalog, item) in groups[courseFilter])
            {
                var entry = catalog.Find(item.Id);
                var changed = catalog.Changed(item);
                var rowActions = H(5, B("", () => _ = CourseHistory(catalog, item), "history", "muted", "版本历史"));
                if (subscriptions != null) rowActions.Children.Add(B("", () => _ = CopySubscription(catalog.Address), "link", "muted", "复制订阅地址"));
                if (entry != null)
                    rowActions.Children.Add(B("打开", () => ReadManifest(entry), "lib", "outline"));
                if (entry == null || changed)
                    rowActions.Children.Add(B(entry == null ? "下载清单" : entry.Modified ? "查看差异" : "更新清单",
                        () => _ = UpdateCourse(catalog, item), entry == null ? "queue" : "retry", "soft"));
                var status = entry == null ? "未下载" : changed ? "有更新" : "已是最新";
                if (entry?.Installed?.Pinned == true) status = "已恢复历史版";
                if (entry?.Modified == true) status += " · 本地已修改";
                if (entry?.Working != null) status += " · 编辑待保存";
                var meta = V(5, T(item.Title, 17, "Text", true),
                    T(item.Version.MetadataOnly ? item.Publisher : $"{item.Publisher}   ·   {Bytes(item.Version.Bytes)}",
                        13, "SecondaryText"));
                AddDescription(meta, item.Summary, item.Title, "recommended", catalog.Address, lines: 2);
                var state = V(5, T(status, 13, changed ? "Accent" : "SecondaryText"),
                    T("版本 " + ShortVersion(entry?.Installed?.Version ?? item.Version), 13, "SecondaryText"));
                if (changed) state.Children.Add(T("发布 " + ShortVersion(item.Version), 13, "SecondaryText"));
                state.VerticalAlignment = VerticalAlignment.Center;
                list.Children.Add(Line(Pad(Col("Auto,*,Auto,Auto", CourseCover(), Pad(meta, 18), Pad(state, 10), rowActions), 0, 17)));
            }
            if (list.Children.Count == 0) list.Children.Add(Pad(Wrap(index == null ? "点击「检查更新」获取推荐目录。" :
                courseQuery.Length > 0 ? "没有匹配的清单" : courseFilter == 2 ? "暂无可用更新" :
                courseFilter == 1 ? "还没有下载清单" : "暂无推荐清单"), 0, 26));
        }
        Fill();
        search.TextChanged += (_, _) =>
        {
            if (search != courseSearch || search.Text == courseQuery) return;
            courseQuery = search.Text ?? "";
            scroll.Offset = default;
            Fill();
        };
        Dispatcher.UIThread.Post(() => scroll.Offset = offset, DispatcherPriority.Loaded);
        var last = index == null ? "尚未检查" : $"上次检查  {index.Checked.LocalDateTime:yyyy-MM-dd HH:mm}";
        return Rows("98,68,Auto,*,52", Line(header), Col("*,Auto", tabs, search), Notice(), scroll,
            Line(Col("*,Auto", T(courseNotice, 14), T(last, 13, "SecondaryText")), true));
    }

    private async Task CourseHistory(Recommendations catalog, Recommendation item)
    {
        Edition[]? versions = null;
        await Run("正在读取版本历史…", async ct => versions = await catalog.History(item, ct));
        if (versions == null || closing) return;
        var entry = catalog.Find(item.Id);
        var rows = V(8, Wrap(item.Title), Wrap("最近 30 次文件提交。选择版本可先预览差异。"));
        Edition? chosen = null;
        foreach (var version in versions)
        {
            var action = B(entry == null ? "下载此版" : "查看此版", () =>
            {
                chosen = version;
                dismiss?.Invoke();
            }, "", "outline");
            rows.Children.Add(Line(Pad(Col("*,Auto", V(5, T(version.Date + "   ·   " + ShortVersion(version) +
                (entry?.Installed?.Version.Revision == version.Revision ? "   ·   当前版本" : "")),
                Wrap(version.Note)), action), 0, 10)));
        }
        if (versions.Length == 0) rows.Children.Add(Wrap("暂无可用历史版本。"));
        await Dialog("版本历史", rows, width: 610);
        if (chosen != null && !closing) await UpdateCourse(catalog, item, chosen);
    }

    private async Task UpdateCourse(Recommendations catalog, Recommendation item, Edition? historical = null)
    {
        var entry = catalog.Find(item.Id);
        if (entry != null)
        {
            manifests.Refresh(entry);
            if (entry.Error != null) { await Tell("无法更新", entry.Error); return; }
            if (entry.Working != null) { await Tell("请先完成编辑", "保存或放弃当前编辑后再更新。"); return; }
        }
        InstalledEdition? incoming = null;
        var forward = true;
        courseNotice = "";
        var completed = false;
        await Run("正在获取并校验清单…", async ct =>
        {
            if (entry?.Installed != null && historical == null)
                forward = await catalog.Forward(entry, item, ct);
            incoming = await catalog.Fetch(item, historical ?? item.Version, ct);
            ct.ThrowIfCancellationRequested();
            completed = true;
        });
        if (closing || !completed || incoming == null) return;
        // Git 树只有路径和对象 ID。取得正文后才能可靠匹配同编号的本地文件。
        if (entry == null)
        {
            var matches = manifests.Entries.Where(e => !e.IsDraft && e.Installed == null && e.Document.Id == incoming.Original.Id).ToArray();
            if (matches.Length != 0)
            {
                var paths = new ComboBox { ItemsSource = matches.Select(x => x.Source).Prepend("单独保存推荐清单").ToArray(),
                    SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
                if (!await Dialog("发现同编号的本地清单", V(12, Wrap("选择已有路径进行关联后，推荐更新将直接写回所选文件，本地仍可编辑。"), paths),
                    "继续", "取消")) return;
                if (paths.SelectedIndex > 0)
                {
                    entry = matches[paths.SelectedIndex - 1];
                    if (entry.Installed != null) { await Tell("无法关联", "此清单已关联其他来源。"); return; }
                    manifests.Refresh(entry);
                    if (entry.Error != null) { await Tell("无法关联", entry.Error); return; }
                    if (entry.Working != null) { await Tell("请先完成编辑", "保存或放弃当前编辑后再关联。"); return; }
                }
            }
        }
        try
        {
            var historicalVersion = historical != null && incoming.Version.ContentId != item.Version.ContentId;
            var target = incoming with { Pinned = historicalVersion };
            var document = target.Original;
            if (entry != null)
            {
                var basis = entry.Installed?.Original;
                if (basis == null && entry.LastHash != target.Hash)
                {
                    var diff = new ManifestMerge(entry.Document, entry.Document, target.Original);
                    var method = new ComboBox { ItemsSource = new[] { "保留本地内容并关联", "使用发布版替换本地内容" }, SelectedIndex = 0 };
                    if (!await Dialog("关联已有文件", V(10, Wrap("没有共同版本，无法推断本地修改。请核对发布版与当前文件的差异。"),
                        Summary(diff), method), "确认关联", "取消")) return;
                    if (method.SelectedIndex == 0) document = entry.Document;
                }
                else if (basis != null && (entry.Modified || historical != null || !forward || entry.Installed!.Pinned))
                {
                    if (target.Recommended)
                    {
                        var diff = new ManifestMerge(entry.Document, entry.Document, target.Original);
                        var warning = entry.Modified ? "将覆盖此文件的本地修改。" : "将替换当前文件。";
                        if (!await Dialog("核对推荐版本", V(10, Wrap(entry.Source!, "Text"),
                            Wrap((!forward ? "无法确认版本先后。" : "") + warning + "请确认使用所选发布版。"),
                            Summary(diff)), "确认覆盖", "取消", 640)) return;
                    }
                    else
                    {
                        var hint = !forward ? "无法确认版本先后，请核对后继续。" : "保存前将备份原文件，保留独立的本地修改。";
                        var resolved = await MergePreview(entry, target, hint);
                        if (resolved == null) return;
                        document = resolved;
                    }
                }
            }
            if (closing) return;
            catalog.Install(target, entry, document);
            courseNotice = entry == null ? "已订阅，可在资源库离线打开。" : "已保存到原文件。";
            Draw();
        }
        catch (Exception ex) when (ManifestLibrary.FileProblem(ex))
        {
            await Tell("未能保存清单", LocalData.Reason(ex));
        }
    }

    private async Task<Manifest?> MergePreview(ShelfEntry entry, InstalledEdition target, string hint)
    {
        var merge = new ManifestMerge(entry.Installed!.Original, entry.Document, target.Original);
        var info = V(10, Wrap($"{ShortVersion(entry.Installed!.Version)}  →  {ShortVersion(target.Version)}    {hint}"), Summary(merge));
        if (!await Dialog("核对清单变化", info, merge.Conflicts.Count > 0 ? "处理冲突" : "确认更新", "取消", 640)) return null;
        List<bool> decisions = [];
        foreach (var conflict in merge.Conflicts)
        {
            var choice = new ComboBox { ItemsSource = new[] { "保留本地", "采用发布版" }, SelectedIndex = 0 };
            if (!await Dialog($"处理冲突  {decisions.Count + 1} / {merge.Conflicts.Count}",
                V(10, Wrap(conflict.Path, "Text"), Wrap("本地   " + conflict.Local),
                    Wrap("发布版   " + conflict.Remote), choice), "确认选择", "取消", 620)) return null;
            decisions.Add(choice.SelectedIndex == 1);
        }
        return merge.Resolve(decisions);
    }

    private static Control Summary(ManifestMerge merge)
    {
        var list = V(5);
        foreach (var line in merge.Changes.Take(80)) list.Children.Add(T(line, 13, "SecondaryText"));
        var scroll = Scroll(list);
        scroll.MaxHeight = 220;
        return V(8, Wrap($"新增 {merge.Added} 项   ·   修改 {merge.Updated} 项   ·   移除 {merge.Removed} 项   ·   冲突 {merge.Conflicts.Count} 项", "Text"),
            scroll, Wrap(merge.Changes.Count > 80 ? "仅展示前 80 项。" : ""));
    }

    private async Task UpdateAll((Recommendations Catalog, Recommendation Item)[] items)
    {
        int done = 0, skipped = 0;
        var failed = new List<string>();
        await Run("正在更新清单…", async ct =>
        {
            foreach (var (catalog, item) in items)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var entry = catalog.Find(item.Id)!;
                    manifests.Refresh(entry);
                    if (!catalog.CanAutoUpdate(entry) || !await catalog.Forward(entry, item, ct)) { skipped++; continue; }
                    var target = await catalog.Fetch(item, item.Version, ct);
                    ct.ThrowIfCancellationRequested();
                    catalog.Install(target, entry, target.Original);
                    done++;
                }
                catch (Exception) when (!ct.IsCancellationRequested) { failed.Add(item.Title); }
            }
        });
        courseNotice = $"已更新 {done} 份，需确认 {skipped} 份，失败 {failed.Count} 份。" + string.Join("、", failed);
        Draw();
    }
}
