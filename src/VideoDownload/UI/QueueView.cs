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
    private int filter;
    private TextBlock? rate;
    private TextBlock? rateUnit;
    private readonly SpeedHistory speedHistory = new();
    private DownloadGraph? graph;
    private TextBlock? graphEnd;
    private StackPanel? items;
    private ScrollViewer? viewport;
    private Vector listOffset;
    private bool searchOpen;
    private string searchText = "";
    private readonly Dictionary<Job, Action> progressViews = [];
    private readonly List<TextBlock> counters = [];
    private static readonly string[] filters = ["全部", "进行中", "已暂停", "等待中", "需处理"];

    /// <summary>
    /// 队列首页。回车解析，Shift 加回车换行。用户输入保存在窗口状态中，主题切换后仍能继续编辑。
    /// </summary>
    private Control QueueView()
    {
        rate = T("0.00", compact ? 42 : 50, "Text", true);
        rate.FontFamily = new FontFamily("Segoe UI");
        rateUnit = T("MB/s", 16, "SecondaryText", true);
        graph = new DownloadGraph(speedHistory) { IsHitTestVisible = false };
        graphEnd = T("", 11, "SecondaryText");
        var trend = Rows("*,Auto", graph,
            Col("*,Auto", T("最近 30 秒", 11, "SecondaryText"), graphEnd));
        trend.Margin = new Thickness(0, 12, 8, 12);
        var speed = V(
            0,
            H(7, Icon("down", "Accent", 14), T("实时下载速度", 13, "SecondaryText")),
            new Viewbox
            {
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = H(10, rate, rateUnit)
            }
        );
        speed.VerticalAlignment = VerticalAlignment.Center;
        var header = Col(narrow ? "210,*" : "260,*", speed, trend);
        header.Height = compact ? 100 : 128;
        address = new TextBox
        {
            Text = input,
            PlaceholderText = "粘贴课程、视频或文件链接，支持多行",
            FontSize = 14,
            Foreground = C("Text"),
            PlaceholderForeground = C("SecondaryText"),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            MaxHeight = 84,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(12, 6),
        };
        address.Classes.Add("link");
        address.TextChanged += (_, _) => input = address.Text ?? "";
        address.AddHandler(
            KeyDownEvent,
            (_, e) =>
            {
                if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                {
                    e.Handled = true;
                    _ = Parse(address.Text ?? "");
                }
            },
            Avalonia.Interactivity.RoutingStrategies.Tunnel
        );
        var submit = B("解析链接", () => _ = Parse(address.Text ?? ""), "", "primary");
        var arrow = Icon("arrow", "OnAccent");
        submit.Content = H(12, T("解析链接", 14, "OnAccent", true), arrow);
        var entry = new Border
        {
            Background = C("Surface"),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            BorderBrush = C("Border"),
            Padding = new Thickness(19, 7, 8, 7),
            MinHeight = compact ? 52 : 58,
            Child = Col(
                "Auto,*,Auto,Auto",
                Icon("link", "SecondaryText", 21),
                address,
                Pad(T("Ctrl + V", 12, "SecondaryText"), 15),
                submit
            ),
        };
        Motion.LinkBox(entry, address, submit, arrow, reduceMotion);
        var list = NewList();
        var error = Notice();
        var root = Rows("Auto,Auto,Auto,Auto,*", header, entry, error, Line(Filters()), list);
        UpdateList();
        RefreshProgress();
        return root;
    }

    // 队列命令和设置保存都可能改变存储故障状态。只更新提示，保留输入焦点和明细。
    private Control Notice(bool storageOnly = false)
    {
        var host = new Border();
        string? previous = null;
        void Refresh()
        {
            var text = queue.StorageError ?? (storageOnly ? "" : message);
            bool details = !storageOnly && parseErrors.Count > 0;
            if (text == "" && details) text = $"{parseErrors.Count} 条解析失败";
            if (text == previous) return;
            previous = text;
            host.IsVisible = text != "";
            host.Child = text == "" ? null : Pad(
                Col("*,Auto", Wrap(text, "Error", 13), details
                    ? B("解析结果", () => _ = ShowParseDetails(), "", "muted") : new Border()), 2, 6);
        }
        WatchQueue(host, Refresh);
        host.AttachedToVisualTree += (_, _) => workspaceRef.StorageChanged += Refresh;
        host.DetachedFromVisualTree += (_, _) => workspaceRef.StorageChanged -= Refresh;
        return host;
    }

    private ScrollViewer NewList()
    {
        progressViews.Clear();
        items = V(0);
        viewport = Scroll(items);
        viewport.ScrollChanged += (_, _) => listOffset = viewport.Offset;
        var offset = listOffset;
        var list = viewport;
        Dispatcher.UIThread.Post(() => list.Offset = offset, DispatcherPriority.Loaded);
        return list;
    }

    private void Search()
    {
        searchOpen = !searchOpen;
        searchText = "";
        Draw();
    }

    private Control SearchBox()
    {
        var box = new TextBox
        {
            Width = narrow ? 152 : 210,
            PlaceholderText = page == 1 ? "搜索标题、文件名或来源" : "搜索名称或来源",
            Text = searchText,
            VerticalAlignment = VerticalAlignment.Center,
            MaxHeight = 36,
        };
        box.TextChanged += (_, _) =>
        {
            searchText = box.Text ?? "";
            UpdateList();
        };
        Dispatcher.UIThread.Post(() => box.Focus());
        return box;
    }

    private Control Filters()
    {
        counters.Clear();
        var tabs = H(narrow ? 9 : 20);
        for (int i = 0; i < filters.Length; i++)
        {
            var index = i;
            var number = T("0", 12, "SecondaryText");
            counters.Add(number);
            var tab = B(
                filters[i],
                () =>
                {
                    filter = index;
                    listOffset = default;
                    Draw();
                }
            );
            tab.Content = H(
                6,
                T(filters[i], 14, i == filter ? "Text" : "SecondaryText", i == filter),
                number
            );
            tab.Padding = new Thickness(1, 0);
            tab.Height = compact ? 51 : 61;
            tabs.Children.Add(
                new Border
                {
                    Child = tab,
                    BorderBrush = i == filter ? C("Accent") : Brushes.Transparent,
                    BorderThickness = new Thickness(0, 0, 0, 3),
                }
            );
        }
        var batch = B("全部暂停", () => queue.SetBatchPaused(!queue.CanResumeBatch), "pause", "muted");
        WatchQueue(batch, () =>
        {
            batch.IsEnabled = !queue.BatchPausePending;
            var resume = queue.CanResumeBatch;
            if (batch.Tag is bool previous && previous == resume) return;
            batch.Tag = resume;
            var caption = resume ? "全部继续" : "全部暂停";
            batch.Content = H(8, Icon(resume ? "play" : "pause", "SecondaryText"), T(caption, 14, "SecondaryText"));
            Avalonia.Automation.AutomationProperties.SetName(batch, caption);
        });
        return Col(
            "Auto,*,Auto",
            tabs,
            new Border(),
            H(
                4,
                searchOpen ? SearchBox() : new Border(),
                B("", Search, searchOpen ? "close" : "search", "muted", "搜索队列"),
                new Border
                {
                    Height = 20,
                    Background = C("Divider"),
                    Width = 1,
                },
                batch
            )
        );
    }

    private static int Index(Job job) =>
        job.State switch
        {
            Status.Running => 1,
            Status.Paused => 2,
            Status.Waiting => 3,
            _ => 4,
        };

    /// <summary>
    /// 列表只在任务状态、筛选或页面变化时重建，字节进度使用现有行更新，避免下载时频繁重排。
    /// </summary>
    private void UpdateList()
    {
        if (page == 3 || items == null || selection != null || openedManifest != null || showRecommended || closing)
            return;
        progressViews.Clear();
        if (page != 0)
        {
            FillArchive();
            return;
        }
        items.Children.Clear();
        var tasks = queue.Jobs.Where(j => j.Finished == null).ToList();
        for (int i = 0; i < counters.Count; i++)
            counters[i].Text = tasks.Count(j => i == 0 || Index(j) == i).ToString();
        foreach (var job in tasks.Where(j => (filter == 0 || Index(j) == filter) && Matches(j)))
            items.Children.Add(JobRow(job));
        if (items.Children.Count == 0)
        {
            if (tasks.Count > 0)
            {
                items.Children.Add(Pad(T("当前筛选下没有任务", 14, "SecondaryText"), 0, 28));
                return;
            }
            var empty = V(
                13,
                Icon("queue", "Paused", 38),
                T("粘贴链接开始下载", 19, "Text", true),
                T(
                    "支持 "
                        + string.Join("、", sites.All.Values.Where(s => s is not Infrastructure.ILibraryCatalog).Select(s => s.Name))
                        + " 的视频和剧集链接",
                    14,
                    "SecondaryText"
                ),
                B("浏览资源库", () => Navigate(2), "lib", "accent")
            );
            foreach (var child in empty.Children)
                child.HorizontalAlignment = HorizontalAlignment.Center;
            items.Children.Add(Pad(empty, 0, compact ? 44 : 106));
        }
    }

    private bool Matches(Job j) =>
        new[] { j.Title, j.Source }
            .Concat(j.Files.Select(f => Path.GetFileName(f.Output.Path)))
            .Any(s => s.Contains(searchText, StringComparison.OrdinalIgnoreCase));

    private static string PhaseName(TransferPhase phase) => phase switch
    {
        TransferPhase.Downloading => "下载中",
        TransferPhase.WaitingForConnection => "等待连接",
        TransferPhase.Processing => "正在处理",
        _ => "正在准备",
    };

    /// <summary>
    /// 标题和曲线共用同一批下载连接的速率，不重复累计分块。
    /// </summary>
    private void RefreshProgress()
    {
        if (selection != null || page != 0 || rate == null || graph == null ||
            WindowState == WindowState.Minimized)
            return;
        var active = queue.Jobs.SelectMany(j => j.Files).Where(e => e.State == Status.Running && e.Phase == TransferPhase.Downloading).ToList();
        var bytes = active.Sum(e => e.Progress?.Speed ?? 0);
        var small = bytes is > 0 and < 1048576;
        var value = bytes / (small ? 1024 : 1048576);
        rate.Text = value.ToString(value < 100 ? "0.00" : "0.0");
        rateUnit!.Text = small ? "KB/s" : "MB/s";
        if (speedHistory.Record(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency, bytes, active.Count > 0))
            graph.InvalidateVisual();
        graphEnd!.Text = speedHistory.Active ? "现在" : speedHistory.Samples.Count > 0 ? "已停止传输" : "暂无传输";
        foreach (var action in progressViews.Values)
            action();
    }

    /// <summary>
    /// 每行绑定一个任务。进度回调只刷新当前行的数据，按策略最新的恢复能力决定按钮是否可用。
    /// </summary>
    private Control JobRow(Job job)
    {
        var state = job.State;
        var hold = state == Status.Paused ? job.Files.FirstOrDefault(e => e.State == Status.Paused &&
            e.Failure is FailureKind.SiteLimit or FailureKind.SiteConfirmation) : null;
        var color =
            state == Status.Running ? "Accent"
            : state is Status.Failed or Status.Login or Status.Restart ? "Error"
            : "SecondaryText";
        var action = B("", () => _ = Act(job), "", "outline");
        action.MinWidth = 80;
        var caption = T("", 14, color, true);
        var note = Wrap("", "SecondaryText", 12);
        note.TextAlignment = TextAlignment.Right;
        var count = T("", 12, "SecondaryText");
        var progress = ProgressStrip(color == "SecondaryText" ? "Paused" : color);
        var line = Col("*,Auto", progress, Pad(count, 10));
        var stage = T("", 12, color, true);
        var cover = Cover(job.Cover, narrow ? 94 : 114, new QueueArtwork(job.Id));
        void OpenDetails() => Details(job, cover);
        var label = B(job.Title, OpenDetails);
        label.Padding = new Thickness(0);
        label.HorizontalContentAlignment = HorizontalAlignment.Left;
        label.Content = T(job.Title, 16, "Text", true);
        label.MinHeight = 23;
        ToolTip.SetTip(label, job.Title);
        var sources = job
            .Files.Select(f => f.Output.File.Site)
            .Distinct()
            .Select(id => sites.All.GetValueOrDefault(id)?.Name ?? id);
        var source = string.Join("、", sources);
        var info = T(
            $"{source}    ·    {job.Files.Count(f => f.Done)} / {job.Files.Count} 个文件",
            13,
            "SecondaryText"
        );
        var details = V(4, label, info, new Grid { Children = { line, stage } });
        details.VerticalAlignment = VerticalAlignment.Center;
        var stats = V(6, caption, note);
        stats.VerticalAlignment = VerticalAlignment.Center;
        stats.HorizontalAlignment = HorizontalAlignment.Right;
        caption.HorizontalAlignment = note.HorizontalAlignment = HorizontalAlignment.Right;
        var more = B("", OpenDetails, "more", "muted", "任务详情");
        var right = H(5, action, more);
        right.HorizontalAlignment = HorizontalAlignment.Right;
        var row = Col(
            narrow ? "97,*,166,139" : "120,*,174,145",
            cover,
            Pad(details, 18),
            stats,
            right
        );
        row.MinHeight = compact ? 88 : 96;
        row.Background = Brushes.Transparent;
        row.PointerEntered += (_, _) => row.Background = C("Hover");
        row.PointerExited += (_, _) => row.Background = Brushes.Transparent;
        progressViews[job] = () =>
        {
            var active = job.Files.Where(e => e.State == Status.Running).ToArray();
            var now = active.FirstOrDefault()?.Progress;
            var phases = active.GroupBy(e => e.Phase).OrderBy(g => g.Key).ToArray();
            var speed = phases.FirstOrDefault(g => g.Key == TransferPhase.Downloading)?.Sum(e => e.Progress?.Speed ?? 0) ?? 0;
            var phase = phases.FirstOrDefault()?.Key ?? TransferPhase.Preparing;
            var p = now ?? job.Files.FirstOrDefault(f => !f.Done)?.Progress;
            var mode = active.Any(e => e.Progress?.Recovery == Recovery.Restart) ? Recovery.Restart : p?.Recovery;
            var (name, button, icon) = state switch
            {
                Status.Waiting => ("等待中", "优先", "arrow"),
                Status.Paused when hold?.Failure == FailureKind.SiteConfirmation => ("需要官网确认", "继续", "play"),
                Status.Paused when hold?.Failure == FailureKind.SiteLimit => ("站点限流", "继续", "play"),
                Status.Paused => ("已暂停", "继续", "play"),
                Status.Login => ("需要登录", "登录", "link"),
                Status.Restart => ("需重新下载", "重下", "retry"),
                Status.Failed => (
                    $"{job.Files.Count(f => f.State == Status.Failed)} 个文件失败",
                    "补下",
                    "retry"
                ),
                _ => (
                    speed > 0 ? Bytes(speed) + "/s" : PhaseName(phase),
                    mode == Recovery.Restart ? "停止" : "暂停",
                    "pause"
                ),
            };
            if (action.Tag?.ToString() != button)
            {
                action.Tag = button;
                action.Content = H(
                    6,
                    Icon(icon, state == Status.Paused ? "Accent" : "Text", 14),
                    T(button, 13, state == Status.Paused ? "Accent" : "Text")
                );
                Avalonia.Automation.AutomationProperties.SetName(action, button);
            }
            action.IsEnabled =
                state != Status.Running
                || active.All(e => e.Phase == TransferPhase.WaitingForConnection
                    || e.Progress?.Recovery is Recovery.Bytes or Recovery.Segment or Recovery.Restart);
            caption.Text = name;
            var done = job.Files.Count(f => f.Done);
            // 文件等权。未知大小只在完成时计入，避免把阶段说明或预估大小当作精确进度。
            double completed = done;
            bool known = false;
            foreach (var file in job.Files)
            {
                if (file.State is not (Status.Running or Status.Paused) ||
                    file.Progress is not { Total: > 0 } transfer) continue;
                known = true;
                completed += Math.Clamp((double)transfer.Received / transfer.Total.Value, 0, 1);
            }
            var fraction = completed / job.Files.Count;
            progress.Value = fraction;
            count.Text = known ? $"{fraction:P1}" : $"{done}/{job.Files.Count}";
            stage.IsVisible = job.Files.Count == 1 && p is { Recovery: Recovery.Segment, Total: null, Stage.Length: > 0 }
                && state is Status.Running or Status.Paused;
            line.IsVisible = !stage.IsVisible;
            if (stage.IsVisible) stage.Text = p!.Stage;
            if (job.Files.Count == 1)
                info.Text = p?.Received > 0 ? $"{source}    ·    已接收 {Bytes(p.Received)}" : source;
            note.Text = active.Length > 1
                ? string.Join("\n", phases.Select(g => $"{g.Count()} 个{PhaseName(g.Key)}").Chunk(2)
                    .Select(pair => string.Join(" · ", pair)))
                : (phase == TransferPhase.Downloading ? Remaining(now) : null) ?? (
                state == Status.Waiting ? "等待空闲位置"
                : hold?.Failure == FailureKind.SiteConfirmation ? "请在设置中确认账号"
                : hold?.Failure == FailureKind.SiteLimit ? "稍后手动继续"
                : job.Files.Count == 1 && state == Status.Running && speed > 0 ? "下载中"
                : p?.Received > 0 && job.Files.Count > 1 ? "已接收 " + Bytes(p.Received)
                : "查看任务详情"
            );
        };
        progressViews[job]();
        if (!reduceMotion && state == Status.Running) Motion.Smooth(progress);
        return Line(row);
    }

    /// <summary>
    /// 统一处理任务行主操作。可能丢失部分进度的停止或重下必须先确认，手动暂停不等于批量暂停。
    /// </summary>
    private async Task Act(Job job)
    {
        var state = job.State;
        switch (state)
        {
            case Status.Waiting:
                queue.Prioritize(job);
                break;
            case Status.Login:
                await Login(job.Files.First(f => f.State == Status.Login).RequiredSite);
                break;
            case Status.Running:
                if (
                    job.Files.Any(e => e.State == Status.Running && e.Progress?.Recovery == Recovery.Restart)
                    && !await Tell(
                        "停止下载？",
                        "当前文件无法续传，下次需要重下。其他已完成文件将保留。",
                        "停止"
                    )
                )
                    return;
                if (job.State == Status.Running)
                    queue.Pause(job);
                break;
            case Status.Restart:
                var confirmed = job.Files.Where(f => f.State == Status.Restart).Select(f => f.Id).ToHashSet();
                if (
                    await Tell(
                        "重新下载未完成部分？",
                        "无法复用的片段将从头下载，已完成文件将保留。",
                        "重新下载"
                    )
                )
                    queue.Resume(job, state, confirmed);
                break;
            case Status.Paused:
            case Status.Failed:
                queue.Resume(job, state);
                break;
        }
    }
}
