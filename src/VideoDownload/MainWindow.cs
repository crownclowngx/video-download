using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Optimization;
using VideoDownload.Manifests;
using static VideoDownload.Ui;

namespace VideoDownload;

/// <summary>
/// 主窗口维护导航、焦点和弹层。各页面按职责拆到 UI 目录的分部类中，共享一个 ShellView。
/// 页面允许重新创建，选择、队列和账号状态保存在界面控件之外。
/// </summary>
public partial class MainWindow : Window
{
    private readonly Sites sites;
    private readonly InputResolver inputs;
    private readonly DownloadQueue queue;
    private readonly AppPreferences settings;
    private readonly MediaTools mediaTools;
    private readonly IExtractionManagement? extraction;
    private readonly Bandwidth bandwidth;
    private readonly ITemporaryStorage temporary;
    private readonly ShellView view = new();
    private ContentControl Header => view.Header;
    private ContentControl Footer => view.Footer;
    private ContentControl Body => view.Body;
    private ContentControl Modal => view.Modal;
    private Grid Shell => view.Shell;
    private Border Shade => view.Shade;
    private readonly IUserWorkspace workspaceRef;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? busy;
    private int page;
    private bool reduceMotion;
    private bool hideToolRail;
    private bool compact,
        narrow,
        closing,
        ready;
    private string input = "",
        message = "",
        saveTo = "";
    private TextBox? address;
    private Selection? selection;
    private Action? dismiss;
    private readonly string[] titles = ["下载队列", "历史记录", "资源库", "工具"];
    private readonly string[] icons = ["queue", "history", "lib", "tools"];

    public MainWindow(Sites sites, DownloadQueue queue, IUserWorkspace workspace, MediaTools mediaTools,
        InputResolver inputs, Bandwidth bandwidth, ITemporaryStorage temporary, ManifestLibrary manifests,
        IExtractionManagement? extraction = null, RecommendedCourses? recommendations = null,
        Subscriptions? subscriptions = null, OptimizationQueue? optimizations = null)
    {
        this.optimizations = optimizations;
        if (optimizations != null) optimizations.Changed += OptimizationChanged;
        this.manifests = manifests;
        this.recommendations = recommendations;
        this.subscriptions = subscriptions;
        this.sites = sites;
        this.inputs = inputs;
        this.queue = queue;
        settings = workspace.Preferences;
        this.mediaTools = mediaTools;
        this.extraction = extraction;
        this.bandwidth = bandwidth;
        this.temporary = temporary;
        ApplyBudget();
        workspaceRef = workspace;
        Title = "拾流";
        Width = 1280;
        Height = 850;
        MinWidth = 900;
        MinHeight = 640;
        WindowDecorations = WindowDecorations.BorderOnly;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI, sans-serif");
        Content = view;
        SetColors(settings.Dark);
        Opened += (_, _) =>
        {
            ready = true;
            LoadManifests();
            Draw();
            if (subscriptions != null) _ = StartupChecks(lifetime.Token);
            timer.Start();
            optimizations?.Pump();
            if (extraction != null) _ = MonitorUpdates(extraction, lifetime.Token);
            queue.Pump();
            foreach (var auth in sites.Accounts.Values.Where(a => a.Account != null))
                _ = Validate(auth);
            address?.Focus();
        };
        SizeChanged += (_, args) =>
        {
            var small = args.NewSize.Height < 750;
            var thin = args.NewSize.Width < 1020;
            Body.Margin = new Thickness(Math.Clamp(args.NewSize.Width * .04, 24, 68), 0);
            bool hideRail = args.NewSize.Width <= 1100;
            if (!ready || compact == small && narrow == thin && (page != 3 || hideRail == hideToolRail))
                return;
            hideToolRail = hideRail;
            compact = small;
            narrow = thin;
            if (busy == null)
                Draw();
        };
        timer.Tick += (_, _) => { RefreshProgress(); RefreshOptimization(); };
        // 状态变化后安排下一次调度，不在事件栈内递归启动新文件。定时器只刷新可见的进度。
        workspace.StorageChanged += () => Dispatcher.UIThread.Post(() =>
        {
            if (closing) return;
            if (selection == null) UpdateList();
            if (workspace.StorageError == null) queue.Pump();
        });
        queue.Changed += () =>
        {
            if (closing)
                return;
            if (selection == null)
                UpdateList();
            Dispatcher.UIThread.Post(queue.Pump);
        };
        // 窗口关闭分两步。先取消登录、解析和下载，再等待正在写文件的后台任务退出。
        Closing += (_, args) =>
        {
            if (closing)
            {
                args.Cancel = !AllIdle;
                return;
            }
            if (!LeaveManifest())
            {
                args.Cancel = true;
                return;
            }
            closing = true;
            timer.Stop();
            lifetime.Cancel();
            busy?.Cancel();
            dismiss?.Invoke();
            queue.Shutdown();
            optimizations?.Shutdown();
            if (!AllIdle)
            {
                args.Cancel = true;
                _ = WaitUntilIdle();
            }
        };
        AddHandler(KeyDownEvent, Shortcuts, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    private async Task WaitUntilIdle()
    {
        while (!AllIdle)
            await Task.Delay(100);
        Close();
    }

    private static async Task Validate(IAuthProvider auth)
    {
        try
        {
            await auth.Validate(CancellationToken.None);
        }
        catch (Exception)
        { /* A network failure leaves the previous identity intact. */
        }
    }

    /// <summary>
    /// 快捷键在隧道阶段处理，Esc 优先关闭最上层操作，避免关闭弹层时又退出选择页。
    /// </summary>
    private void Shortcuts(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (dismiss != null)
                dismiss();
            else if (busy != null)
                busy.Cancel();
            else if (historyBatch != null)
                SetHistoryMode(false);
            else if (page == 3 && clipDraft != null)
                CloseClipDraft();
            else if (selection != null)
                Back();
            else if (manifestSearch is { IsFocused: true, Text.Length: > 0 } && openedManifest != null)
                manifestSearch.Text = "";
            else if (openedManifest != null)
                ManifestBack();
            else if (showRecommended)
                Navigate(2);
            else
                return;
            e.Handled = true;
        }
        if (dismiss != null || busy != null) return;
        if (HistoryShortcut(e)) return;
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control))
            return;
        if (editor is { } active && !preview && e.Key is Key.S or Key.Z or Key.Y)
        {
            if (e.Key == Key.S)
            {
                if (active.Draft.OriginalPath != null) _ = SaveOriginal();
                else { pendingSave = true; SaveDraft(); }
            }
            else EditStep(() => active.Undo(e.Key == Key.Y || e.KeyModifiers.HasFlag(KeyModifiers.Shift)));
            e.Handled = true;
            return;
        }
        if (e.Key == Key.L)
        {
            Navigate(0);
            address?.Focus();
            address?.SelectAll();
            e.Handled = true;
        }
        if (e.Key == Key.F && openedManifest != null && selection == null)
        {
            if (editor != null && !preview && narrow && showDetail)
            {
                showDetail = false;
                Draw();
            }
            manifestSearch?.Focus();
            manifestSearch?.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.F && showRecommended && selection == null)
            courseSearch?.Focus();
        else if (e.Key == Key.F && selection == null)
        {
            if (page == 3) ToggleClipSearch(); else Search();
            e.Handled = true;
        }
    }

    private void Navigate(int target)
    {
        if (busy != null || !LeaveManifest())
            return;
        var previous = page;
        historyBatch = null;
        historyNotice = null;
        refreshHistory = null;
        page = target;
        showRecommended = false;
        selection = null;
        message = "";
        searchText = "";
        searchOpen = false;
        listOffset = default;
        Draw(previous != target && !reduceMotion ? previous : null);
    }

    private void Back()
    {
        selection = null;
        if (openedManifest != null) parseErrors.Clear();
        message = "";
        Draw();
    }

    /// <summary>
    /// 重建当前页的视觉内容。只有 selection 存在才进入选择页，page 仍记录返回位置。
    /// </summary>
    private void Draw() => Draw(null);

    private void Draw(int? previousPage)
    {
        if (closing)
            return;
        Background = C("Canvas");
        Foreground = C("Text");
        Header.Content = Top(previousPage);
        Footer.Content = openedManifest != null && selection == null ? ManifestFooter() : Bottom();
        if (selection != null)
            Body.Content = Picker(selection);
        else if (openedManifest != null)
            Body.Content = editor != null && !preview ? EditorPage(editor) : ReaderPage(openedManifest);
        else if (showRecommended && mySubscriptions)
            Body.Content = SubscriptionsPage();
        else if (showRecommended)
            Body.Content = RecommendedPage();
        else
            Body.Content = page switch { 0 => QueueView(), 3 => OptimizationPage(), _ => Archive() };
        if (previousPage != null && Body.Content is Control content)
            Motion.Enter(content);
    }

    private Control Top(int? previousPage)
    {
        var logo = new Avalonia.Controls.Shapes.Path
        {
            Width = 36,
            Height = 36,
            Fill = C("Accent"),
            Data = Geometry.Parse(
                "M2 5h8l8 14-4 7zM15 5h8l3.6 6.3-4 7zM27 13l4 7-7 12h-8z M28 7a3 3 0 1 0 6 0a3 3 0 1 0 -6 0"
            ),
        };
        var nav = H(narrow ? 10 : 27);
        nav.Height = 66;
        var indicator = new Border
        {
            Height = 3, Background = C("Accent"), VerticalAlignment = VerticalAlignment.Bottom,
            CornerRadius = new CornerRadius(1.5), IsHitTestVisible = false,
        };
        for (int i = 0; i < titles.Length; i++)
        {
            var target = i;
            var b = B(titles[i], () => Navigate(target), icons[i], page == i ? "accent" : "muted");
            b.Padding = new Thickness(7, 0);
            b.Height = 62;
            Control navItem = b;
            if (i == 2 && subscriptions != null)
            {
                subscriptionIndicator = new Border
                {
                    Width = 7, Height = 7, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 15, 0, 0),
                    Background = C("Accent"), IsVisible = subscriptions.HasUpdates, IsHitTestVisible = false,
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top
                };
                navItem = new Grid { Children = { b, subscriptionIndicator } };
            }
            var tab = new Grid { Height = 66, Children = { navItem } };
            if (page == i) tab.Children.Add(indicator);
            nav.Children.Add(tab);
        }
        if (previousPage is int from)
            Motion.SlideIndicator(indicator, nav.Children[from], nav.Children[page]);
        void Maximize() =>
            WindowState =
                WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        updateIndicator = new Border
        {
            Width = 7, Height = 7, CornerRadius = new CornerRadius(4),
            Background = C("Accent"), IsVisible = updateAvailable, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top
        };
        var actions = H(
            5,
            B(
                "",
                () =>
                {
                    settings.Dark = !settings.Dark;
                    SetColors(settings.Dark);
                    workspaceRef.SavePreferences();
                    Draw();
                },
                settings.Dark ? "sun" : "moon",
                "muted",
                "切换主题"
            ),
            new Grid
            {
                Children =
                {
                    B("", () => Preferences(), "settings", "muted", "设置"),
                    updateIndicator
                }
            },
            new Border
            {
                Height = 20,
                Width = 1,
                Margin = new Thickness(10, 0),
                Background = C("Divider"),
            },
            B("", () => WindowState = WindowState.Minimized, "minus", "muted", "最小化"),
            B("", Maximize, "max", "muted", "最大化或还原"),
            B("", Close, "close", "muted", "关闭")
        );
        var drag = new Border { Background = Brushes.Transparent };
        drag.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                if (e.ClickCount == 2)
                    Maximize();
                else
                    BeginMoveDrag(e);
            }
        };
        var brand = H(10, logo, T("拾流", 21, "Text", true));
        brand.Margin = new Thickness(0, 0, narrow ? 24 : 48, 0);
        var bar = Col("Auto,Auto,*,Auto", brand, nav, drag, actions);
        return Line(
            new Border
            {
                Child = bar,
                Padding = new Thickness(narrow ? 22 : 32, 0, 12, 0),
                Background = C("Bar"),
            }
        );
    }

    private Control Bottom()
    {
        string free = "";
        try
        {
            free =
                "可用 "
                + Bytes(new DriveInfo(Path.GetPathRoot(settings.Directory)!).AvailableFreeSpace);
        }
        catch (Exception)
        {
            free = "目录不可用";
        }
        var dir = B("", () => _ = Folder(true), "folder", "muted", "更换默认目录");
        dir.Content = Col(
            "Auto,*",
            Icon("folder"),
            Pad(T(settings.Directory, 12, "SecondaryText"), 10)
        );
        dir.MaxWidth = narrow ? 360 : 630;
        ToolTip.SetTip(dir, settings.Directory);
        var limit = B(
            settings.Limit > 0 ? $"限速 {settings.Limit} MB/s" : "不限速",
            Preferences,
            "gauge",
            "muted"
        );
        return Line(
            new Border
            {
                Background = C("Bar"),
                Padding = new Thickness(narrow ? 24 : 38, 0),
                Child = Col(
                    "Auto,Auto,*,Auto",
                    dir,
                    H(8, Icon("disk", "SecondaryText", 15), T(free, 12, "SecondaryText")),
                    new Border(),
                    limit
                ),
            },
            true
        );
    }

    private async Task Folder(bool global = false)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(
                new() { Title = "选择保存位置" }
            );
            if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } path)
                return;
            workspaceRef.Storage.CheckDirectory(path, 0);
            if (global)
            {
                settings.Directory = path;
                workspaceRef.SavePreferences();
            }
            else
                saveTo = path;
            Draw();
        }
        catch (Exception e)
        {
            await Tell("无法更换目录", LocalData.Reason(e));
        }
    }

    /// <summary>
    /// 使用单窗口中的覆盖层承载对话框。替换内容前先结束上一次等待，退出时归还焦点。
    /// 异步完成源延后执行调用方的后续逻辑，防止新弹层在旧弹层清理期间被关闭。
    /// </summary>
    private Task<bool> Dialog(
        string title,
        Control content,
        string? ok = null,
        string cancel = "关闭",
        double width = 540,
        Control? origin = null,
        bool destructive = false
    )
    {
        dismiss?.Invoke();
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var prior = FocusManager?.GetFocusedElement();
        void End(bool result)
        {
            if (completion.Task.IsCompleted)
                return;
            dismiss = null;
            Modal.Content = null;
            Shell.IsEnabled = true;
            Shade.IsVisible = false;
            prior?.Focus();
            completion.TrySetResult(result);
        }
        dismiss = () => End(false);
        var close = B("", dismiss, "close", "muted", "关闭");
        var cancelButton = B(cancel, dismiss, "", "outline");
        var buttons = H(10, cancelButton);
        if (ok != null)
            buttons.Children.Add(destructive ? DangerButton(ok, () => End(true))
                : B(ok, () => End(true), "", "primary"));
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var layout = V(18, Col("*,Auto", T(title, 19, "Text", true), close), content, buttons);
        var panel = new Border
        {
            Background = C("Surface"),
            CornerRadius = new CornerRadius(14),
            Width = width,
            BorderBrush = C("Border"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(26, 21),
            Child = Scroll(layout),
        };
        if (!reduceMotion && origin?.TranslatePoint(new Point(0, origin.Bounds.Height / 2), this) is { } point)
            Motion.Enter(panel, Math.Clamp((point.Y - Bounds.Height / 2) * .2, -48, 48), zoom: true);
        Modal.Content = panel;
        Shade.IsVisible = true;
        Shell.IsEnabled = false;
        if (destructive) cancelButton.Focus();
        else close.Focus();
        return completion.Task;
    }

    private Task<bool> Tell(string title, string text, string? ok = null) =>
        Dialog(title, Wrap(text), ok, ok == null ? "关闭" : "取消");

    /// <summary>
    /// 一次只允许一个前台解析或预检操作。用户关闭等待框时传递取消信号，
    /// 后台队列不受影响。退出时只清理本操作拥有的弹层。
    /// </summary>
    private async Task Run(string label, Func<CancellationToken, Task> operation, Control? details = null,
        ProgressBar? progress = null)
    {
        if (busy != null)
            return;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        busy = source;
        message = "";
        var wait = Dialog(
            label,
            V(
                12,
                progress ?? new ProgressBar { IsIndeterminate = true, Height = 4 },
                details ?? new TextBlock { IsVisible = false },
                T("可按 Esc 取消", 13, "SecondaryText")
            ),
            null,
            "取消",
            420
        );
        var close = dismiss;
        try
        {
            var work = operation(source.Token);
            if (await Task.WhenAny(work, wait) == wait)
                source.Cancel();
            await work;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception e)
        {
            message = LocalData.Reason(e);
        }
        finally
        {
            if (dismiss == close)
                close?.Invoke();
            busy = null;
            Draw();
        }
    }
}
