using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using VideoDownload.Manifests;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    private readonly Subscriptions? subscriptions;
    private Border? subscriptionIndicator;
    private bool mySubscriptions;
    private int subscriptionFilter;
    private string subscriptionQuery = "";
    private string LibraryBackTitle => !showRecommended ? "资源库" : mySubscriptions ? "我的订阅" : "推荐课程库";

    private async Task StartupChecks(CancellationToken ct)
    {
        await Task.Yield();
        foreach (var entry in subscriptions!.Entries.ToArray())
        {
            if (ct.IsCancellationRequested) return;
            if (entry.Installed?.Options.Startup != true) continue;
            try
            {
                await subscriptions.Check(entry, false, true,
                    () => !closing && busy == null && dismiss == null && openedManifest == null && selection == null, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ManifestLibrary.FileProblem(ex)) { courseNotice = "部分订阅未能检查。"; }
            if (subscriptionIndicator != null) subscriptionIndicator.IsVisible = subscriptions.HasUpdates;
            if (page == 2 && openedManifest == null && selection == null && dismiss == null && !closing)
            {
                if (!showRecommended) UpdateList();
                else if (courseSearch?.IsFocused != true) Draw();
            }
        }
    }

    private void ShowSubscriptions()
    {
        showRecommended = mySubscriptions = true;
        message = courseNotice = "";
        Draw();
    }

    private static string SubscriptionStatus(ShelfEntry entry, Subscription state)
    {
        var installed = entry.Installed!;
        var status = state.Checking ? "正在检查…" : state.Error ?? (state.NeedsFullCheck ? "需下载比较" :
            installed.Pinned ? "已恢复历史版" : state.Changed ? "有更新" :
            state.Catalog.Index?.Checked > DateTimeOffset.MinValue ? "已是最新" : "尚未检查");
        return status + (entry.Modified ? "   ·   本地已修改" : "") +
            (entry.Working != null ? "   ·   有暂存编辑" : "") + (!installed.Options.Startup ? "   ·   手动检查" : "");
    }

    private Control SubscriptionsPage()
    {
        var manager = subscriptions!;
        var rows = manager.Entries.Select(e => (Entry: e, State: manager.For(e))).ToArray();
        var updates = rows.Where(x => x.State.Changed && !x.State.Checking && x.State.Error == null &&
            !x.State.NeedsFullCheck && x.State.Catalog.CanAutoUpdate(x.Entry))
            .Select(x => (x.State.Catalog, x.State.Latest!)).ToArray();
        var actions = H(7, B("检查更新", () => _ = CheckSubscriptions(manager.Entries.ToArray()), "retry", "outline"));
        if (updates.Length > 0) actions.Children.Add(B($"全部更新（{updates.Length}）", () => _ = UpdateAll(updates), "", "soft"));
        actions.Children.Add(B("添加订阅", () => _ = AddSubscription(), "plus", "primary"));
        var title = V(5, T("我的订阅", 23, "Text", true), T("启动时后台检查，可在每份订阅中单独设置。", 13, "SecondaryText"));
        title.VerticalAlignment = VerticalAlignment.Center;
        var header = Col("Auto,*,Auto", B("", () => Navigate(2), "back", "muted", "返回资源库"), Pad(title, 10), actions);
        var tabs = H(6);
        var list = V(0);
        var scroll = Scroll(list);
        var search = courseSearch = new TextBox { Text = subscriptionQuery, Width = narrow ? 185 : 245,
            PlaceholderText = "搜索名称或发布地址", VerticalAlignment = VerticalAlignment.Center };
        void Fill()
        {
            tabs.Children.Clear();
            list.Children.Clear();
            var shown = rows.Where(x => x.Entry.Document.Matches(subscriptionQuery) ||
                x.State.Catalog.Address.Contains(subscriptionQuery, StringComparison.OrdinalIgnoreCase)).ToArray();
            var groups = new[] { shown, shown.Where(x => x.State.Changed).ToArray(),
                shown.Where(x => x.State.Error != null || x.State.NeedsFullCheck).ToArray() };
            string[] headings = ["全部", "可更新", "需检查"];
            for (int i = 0; i < groups.Length; i++)
            {
                var tab = i;
                tabs.Children.Add(B($"{headings[i]}  {groups[i].Length}", () => { subscriptionFilter = tab; Fill(); },
                    "", subscriptionFilter == i ? "soft" : "muted"));
            }
            foreach (var (entry, state) in groups[subscriptionFilter])
            {
                var catalog = state.Catalog;
                var buttons = H(6);
                if (!state.Checking)
                {
                    if (state.NeedsFullCheck)
                        buttons.Children.Add(B("下载并比较", () => _ = CheckSubscriptions([entry], true), "retry", "outline"));
                    else if (state.Error != null)
                        buttons.Children.Add(B("重试", () => _ = CheckSubscriptions([entry]), "retry", "outline"));
                    else if (state.Changed)
                        buttons.Children.Add(B(entry.Modified ? "查看差异" : "更新清单",
                            () => _ = UpdateCourse(catalog, state.Latest!), "retry", "soft"));
                    else buttons.Children.Add(B("", () => _ = CheckSubscriptions([entry]), "retry", "muted", "检查此订阅"));
                }
                buttons.Children.Add(B("打开", () => ReadManifest(entry), "lib", "outline"));
                buttons.Children.Add(B("", () => _ = ManageSubscription(entry), "settings", "muted", "管理订阅"));
                var info = V(6, T(entry.Document.Title, 17, "Text", true), T(catalog.Address, 13, "SecondaryText"),
                    T(SubscriptionStatus(entry, state), 13, state.Error != null ? "Error" : state.Changed ? "Accent" : "SecondaryText"));
                AddDescription(info, entry.Document.DescriptionText, entry.Document.Title, "subscriptions", catalog.Address, lines: 2);
                var check = catalog.Index?.Checked;
                var last = V(5, T("版本 " + ShortVersion(entry.Installed!.Version), 13),
                    T(check > DateTimeOffset.MinValue ? $"上次检查 {check:MM-dd HH:mm}" : "尚未检查", 13, "SecondaryText"));
                last.VerticalAlignment = VerticalAlignment.Center;
                list.Children.Add(Line(Pad(Col("*,Auto,Auto", info, Pad(last, 14), buttons), 0, 17)));
            }
            if (list.Children.Count == 0)
                list.Children.Add(Pad(Wrap(rows.Length == 0 ? "粘贴朋友分享的课程清单链接，或从推荐课程库添加。" :
                    "没有符合筛选条件的订阅。"), 0, 24));
        }
        Fill();
        search.TextChanged += (_, _) =>
        {
            if (search != courseSearch || search.Text == subscriptionQuery) return;
            subscriptionQuery = search.Text ?? "";
            Fill();
        };
        return Rows("98,64,Auto,*,54", Line(header), Col("*,Auto", tabs, search), Notice(), scroll,
            Line(Col("*,Auto", T(courseNotice, 13, "SecondaryText"), B("推荐课程库", () => _ = ShowRecommendations(), "lib", "accent")), true));
    }

    private async Task CheckSubscriptions(ShelfEntry[] entries, bool full = false)
    {
        var manager = subscriptions!;
        int count = 0;
        await Run(full ? "正在下载并比较…" : "正在检查订阅…", async ct =>
        {
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (manager.For(entry).Checking) continue;
                await manager.Check(entry, full, false, () => false, ct);
                count++;
            }
        });
        courseNotice = $"已检查 {count} 份，{entries.Count(e => manager.For(e).Changed)} 份可更新，" +
            $"{entries.Count(e => manager.For(e).Error != null)} 份失败。";
        Draw();
    }

    private async Task CopySubscription(string address)
    {
        try
        {
            if (Clipboard == null) throw new InvalidOperationException();
            await Clipboard.SetTextAsync(address);
            await Tell("已复制订阅地址", "分享这个链接即可订阅发布者的清单。你的本地编辑不会随链接分享。");
        }
        catch (Exception)
        {
            await Dialog("订阅地址", new TextBox { IsReadOnly = true, Text = address });
        }
    }

    private sealed class CheckOptions(SubscriptionOptions settings)
    {
        private readonly CheckBox startup = new() { Content = "启动时自动检查更新", IsChecked = settings.Startup };
        private readonly CheckBox automatic = new() { Content = "启动时自动更新没有本地修改的清单", IsChecked = settings.Automatic };
        private readonly CheckBox full = new() { Content = "无版本信息时，允许下载完整清单进行比较", IsChecked = settings.FullCheck };

        public Control Panel(bool git)
        {
            automatic.IsEnabled = startup.IsChecked == true;
            startup.IsCheckedChanged += (_, _) => automatic.IsEnabled = startup.IsChecked == true;
            full.IsVisible = !git && settings.Digest == null;
            return V(3, startup, automatic, full);
        }

        public SubscriptionOptions Read() => new(startup.IsChecked == true, startup.IsChecked == true && automatic.IsChecked == true,
            full.IsVisible && full.IsChecked == true, settings.Digest);
    }

    private async Task AddSubscription(ShelfEntry? replace = null)
    {
        var manager = subscriptions!;
        var previous = replace?.Installed;
        var url = previous?.Source;
        var digest = previous?.Options.Digest;
        var heading = replace == null ? "添加订阅" : "修改订阅地址";
        while (!closing)
        {
            var address = new TextBox { PlaceholderText = "粘贴 Gitee、GitHub 文件链接或公开 HTTPS 地址", Text = url };
            var checksum = new TextBox { PlaceholderText = "可选，发布者提供的 .sha256 地址", Text = digest };
            AutomationProperties.SetName(address, "课程源地址");
            AutomationProperties.SetName(checksum, "SHA-256 摘要地址");
            var form = V(10, T("课程源地址", 14, "Text", true), address,
                Wrap("需要符合拾流清单格式的公开 JSON。添加前会联网读取清单，不会下载视频和课件。"),
                T("普通 HTTPS 清单的摘要地址", 13, "SecondaryText"), checksum);
            if (!await Dialog(heading, form, "解析并预览", "取消", 590)) return;
            url = address.Text;
            digest = checksum.Text;
            try
            {
                var catalog = manager.Open(url ?? "", digest);
                if (manager.Find(catalog.Address) is { } duplicate && duplicate != replace)
                {
                    if (await Tell("已订阅此地址", duplicate.Document.Title, "打开已有清单")) ReadManifest(duplicate);
                    return;
                }
                InstalledEdition? preview = null;
                await Run("正在读取订阅…", async ct =>
                {
                    var data = await catalog.Preview(ct);
                    ct.ThrowIfCancellationRequested();
                    preview = data;
                });
                if (closing) return;
                if (preview == null)
                {
                    if (message.Length == 0) return;
                    await Tell("无法读取订阅", message);
                    message = "";
                    continue;
                }
                var doc = preview.Original;
                if (previous != null && previous.Original.Id != doc.Id)
                    throw new InvalidDataException("此地址的清单编号不同。如需另一份清单，请单独添加订阅。");
                var options = new CheckOptions((previous?.Options ?? new()) with
                {
                    Digest = !catalog.HasHistory && !string.IsNullOrWhiteSpace(digest) ? digest.Trim() : null
                });
                var root = V(10, Wrap(doc.Title, "Text", 18), Wrap(catalog.Address), Wrap("发布者   " + (doc.Author ?? "未填写")), T(
                    $"{doc.Outline().Count():N0} 个条目   ·   {Bytes(preview.Version.Bytes)}   ·   版本 {ShortVersion(preview.Version)}",
                    13, "SecondaryText"), Wrap(string.Join("   ·   ", doc.Items.Take(4).Select(n => n.Title))),
                    options.Panel(catalog.HasHistory));
                var locals = manifests.Entries.Where(e => !e.IsDraft && !Subscriptions.IsSubscribed(e) && e.Document.Id == doc.Id).ToArray();
                var paths = new ComboBox
                {
                    ItemsSource = new[] { "单独保存为新清单" }.Concat(locals.Select(e => e.Source)).ToArray(),
                    SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
                };
                if (replace == null && locals.Length != 0)
                {
                    root.Children.Add(Wrap("发现同编号的本地清单。选择已有文件可沿用原行，保留本地内容并关联更新。"));
                    root.Children.Add(paths);
                }
                if (!await Dialog("订阅预览", root, replace == null ? "确认订阅" : "确认更换", "取消", 610)) return;
                Manifest? merged = null;
                if (replace != null)
                {
                    manifests.Refresh(replace);
                    if (replace.Error != null || replace.Working != null || previous != replace.Installed)
                        throw new InvalidDataException("本地清单有变化或编辑尚未保存，请核对后重试。");
                    merged = await MergePreview(replace, preview, "更换地址前请核对变化。");
                    if (merged == null) return;
                }
                if (replace == null && paths.SelectedIndex > 0)
                {
                    var local = locals[paths.SelectedIndex - 1];
                    manifests.Refresh(local);
                    if (local.Error != null || Subscriptions.IsSubscribed(local) || local.Working != null || local.Document.Id != doc.Id)
                        throw new InvalidDataException("本地清单不可用、已改变或正在编辑。");
                    manager.Subscribe(catalog, preview, options.Read(), local, local.Document);
                }
                else manager.Subscribe(catalog, preview, options.Read(), replace, merged);
                subscriptionFilter = 0;
                subscriptionQuery = "";
                ShowSubscriptions();
                return;
            }
            catch (Exception e) when (ManifestLibrary.FileProblem(e))
            {
                await Tell("无法添加订阅", LocalData.Reason(e));
            }
        }
    }

    private async Task ManageSubscription(ShelfEntry entry)
    {
        var manager = subscriptions!;
        var state = manager.For(entry);
        var catalog = state.Catalog;
        var options = new CheckOptions(entry.Installed!.Options);
        string? command = null;
        Button ActionButton(string caption, string key) => B(caption, () => { command = key; dismiss?.Invoke(); }, "", "outline");
        var buttons = H(6, ActionButton("复制订阅地址", "copy"), ActionButton("修改地址", "change"));
        if (catalog.HasHistory) buttons.Children.Add(ActionButton("版本历史", "history"));
        buttons.Children.Add(ActionButton("取消订阅", "remove"));
        try
        {
            if (await Dialog("管理订阅", V(12, Wrap(entry.Document.Title, "Text", 17), Wrap(catalog.Address),
                options.Panel(catalog.HasHistory), buttons), "保存设置", "关闭", 630))
            {
                manager.Configure(entry, options.Read());
                Draw();
                return;
            }
            switch (command)
            {
                case "copy": await CopySubscription(catalog.Address); break;
                case "history": await CourseHistory(catalog, state.Latest!); break;
                case "change": await AddSubscription(entry); break;
                case "remove":
                    if (await Tell("取消订阅？", "停止检查更新，保留现有 JSON、编辑进度和已下载的文件。清单将转为本地清单。", "取消订阅"))
                    {
                        manager.Configure(entry, null);
                        Draw();
                    }
                    break;
            }
        }
        catch (Exception e) when (ManifestLibrary.FileProblem(e)) { await Tell("无法保存订阅", LocalData.Reason(e)); }
    }
}
