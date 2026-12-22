using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VideoDownload.Optimization;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    private readonly OptimizationQueue? optimizations;
    private bool AllIdle => queue.Idle && optimizations?.Idle != false && busy == null;
    private Engine? engine;
    private bool checkingDevice;
    private string? deviceError;
    private readonly List<Action> clipTicks = [];
    private Action? detailsTick;
    private int clipFilter;
    private string clipQuery = "";
    private bool clipSearch;
    private Vector clipOffset;
    private Guid? revealBatch;
    private static readonly string[] ClipModes = ["课程优化", "板书优化", "真人视频"];
    private static readonly string[] ClipQuality = ["均衡", "高画质", "较小文件"];
    private static readonly string[] ClipTabs = ["全部", "优化中", "等待中", "已完成", "需处理"];

    private static string ClipDuration(double seconds) =>
        TimeSpan.FromSeconds(seconds).ToString(seconds < 3600 ? @"mm\:ss" : seconds < 86400 ? @"hh\:mm\:ss" : @"d\.hh\:mm\:ss");

    private static string EstimatedTime(double seconds) =>
        seconds < 1 ? "不到 1 秒" : seconds > TimeSpan.MaxValue.TotalSeconds / 2 ? "超出估算范围" : ClipDuration(Math.Ceiling(seconds));

    private void OptimizationChanged()
    {
        if (page == 3 && !closing && clipDraft == null && busy == null)
            Dispatcher.UIThread.Post(() => { if (page == 3 && clipDraft == null && !closing) Draw(); });
    }

    private void RefreshOptimization()
    {
        if (page != 3 || closing) return;
        foreach (var tick in clipTicks) tick();
        detailsTick?.Invoke();
    }

    private void ToggleClipSearch()
    {
        if (optimizations == null) return;
        if (clipDraft != null) { clipDraft.Find = !clipDraft.Find; clipDraft.Query = ""; }
        else { clipSearch = !clipSearch; clipQuery = ""; }
        Draw();
    }

    private async Task CheckEngine()
    {
        if (checkingDevice || optimizations == null) return;
        checkingDevice = true;
        await Task.Yield();
        try
        {
            engine = await optimizations.Processor.Inspect(null, lifetime.Token);
            deviceError = null;
        }
        catch (Exception ex) { engine = null; deviceError = LocalData.Reason(ex); }
        finally { checkingDevice = false; }
        OptimizationChanged();
    }

    private static Control OptimizationUnavailable() =>
        V(6, T("Video2X 不可用", 16, "Text", true), T("当前平台暂不支持视频优化。", 13, "SecondaryText"));

    private Control OptimizationSettings()
    {
        if (optimizations == null) return OptimizationUnavailable();
        var processor = optimizations.Processor;
        var path = Wrap("", size: 13);
        try { path.Text = processor.DirectoryPath; }
        catch (Exception ex) { path.Text = LocalData.Reason(ex); }
        var status = Wrap("", size: 13);
        var buttons = H(6);
        async Task Configure(string? dir, bool save)
        {
            if (save && (!optimizations.Idle || optimizations.Batches.Any(x => x.State() == ClipState.Waiting)))
            {
                status.Text = "请等待优化结束后再更换目录。";
                return;
            }
            buttons.IsEnabled = false;
            try
            {
                if (save) await processor.SelectDirectory(dir, lifetime.Token);
                engine = await processor.Inspect(null, lifetime.Token);
                path.Text = engine.Directory;
                deviceError = null;
                status.Text = $"Video2X {engine.Version} · " + string.Join(" / ", engine.Devices.Select(d => d.Label));
                OptimizationChanged();
            }
            catch (Exception ex) { status.Text = LocalData.Reason(ex); }
            finally { buttons.IsEnabled = true; }
        }
        buttons.Children.AddRange([
            B("选择目录", async () =>
            {
                try
                {
                    var picked = await StorageProvider.OpenFolderPickerAsync(new() { Title = "选择包含 video2x.exe 的可信工具目录" });
                    if (picked.FirstOrDefault()?.TryGetLocalPath() is { } dir) await Configure(dir, true);
                }
                catch (Exception ex) { status.Text = LocalData.Reason(ex); }
            }, "folder", "outline"),
            B("检查设备", () => _ = Configure(null, false), "gauge", "outline"),
            B("恢复内置版", () => _ = Configure(null, true), "", "muted"),
            B("打开目录", () => { if (Directory.Exists(path.Text)) Open(path.Text); }, "", "muted")
        ]);
        return V(6, Line(T("视频优化 · Video2X", 14, "Text", true), true), path, buttons, status);
    }

    private Control OptimizationPage()
    {
        clipTicks.Clear();
        if (optimizations == null)
        {
            var notice = OptimizationUnavailable();
            notice.HorizontalAlignment = HorizontalAlignment.Center;
            notice.VerticalAlignment = VerticalAlignment.Center;
            return notice;
        }
        if (engine == null && deviceError == null) _ = CheckEngine();
        var content = clipDraft == null ? OptimizationList(optimizations) : ClipPicker(clipDraft);
        RefreshOptimization();
        hideToolRail = Bounds.Width <= 1100;
        if (narrow || hideToolRail) return content;
        var card = B("视频优化", () => { if (clipDraft != null) CloseClipDraft(); }, "", "soft");
        card.Content = Col("34,*", Icon("spark", "Accent", 24),
            V(4, T("视频优化", 16, "Accent", true), T("Video2X", 13),
                T(optimizations.Idle ? "空闲" : "1 个优化中", 13, "SecondaryText")));
        card.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        card.HorizontalAlignment = HorizontalAlignment.Stretch;
        card.Padding = new Thickness(12, 14);
        card.CornerRadius = new CornerRadius(12);
        var rail = new Border
        {
            Child = V(20, T("工具", 21, "Text", true), card),
            BorderBrush = C("Divider"),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(0, 24, 18, 0)
        };
        return Col("196,*", rail, new Border { Padding = new Thickness(30, 0, 0, 0), Child = content });
    }

    // 缩略图仅保留在窗口内存中。离开页面后取消尚未完成的抽帧。
    private readonly Dictionary<Clip, byte[]> clipCovers = [];
    private Border ClipCover(Clip clip, double width)
    {
        var border = Cover(null, width);
        Bitmap? bitmap = null;
        CancellationTokenSource? active = null;
        border.AttachedToVisualTree += async (_, _) =>
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            active = request;
            try
            {
                if (!clipCovers.TryGetValue(clip, out var bytes))
                {
                    if (!File.Exists(clip.Source)) return;
                    bytes = await optimizations!.Processor.Still(clip, Math.Min(5, clip.Seconds * .25), request.Token);
                    if (request.IsCancellationRequested) return;
                    if (clipCovers.Count >= 40) clipCovers.Remove(clipCovers.Keys.First());
                    clipCovers[clip] = bytes;
                }
                bitmap = Bitmap.DecodeToWidth(new MemoryStream(bytes), 240);
                border.Child = new Image { Source = bitmap, Stretch = Stretch.UniformToFill };
            }
            catch (Exception) { /* 抽帧不可用时保留视频图标。 */ }
            finally { if (active == request) active = null; }
        };
        border.DetachedFromVisualTree += (_, _) => { active?.Cancel(); bitmap?.Dispose(); bitmap = null; };
        return border;
    }

    private Control OptimizationList(OptimizationQueue service)
    {
        var chosen = service.Batches.FirstOrDefault(b => b.State() == ClipState.Running)?.Settings.Device ?? -1;
        var device = engine == null ? deviceError ?? "正在检测显卡…" :
            (engine.Devices.FirstOrDefault(d => d.Id == chosen) ?? engine.Pick(new Recipe())).Label;
        var hardware = B(device, () => _ = CheckEngine(), "gauge", deviceError == null ? "muted" : "error", "重新检测显卡");
        hardware.MaxWidth = 420;
        ToolTip.SetTip(hardware, device);
        var title = Col("*,Auto", T(Bounds.Width <= 1100 ? "视频优化  /  Video2X" : "视频优化", compact ? 21 : 24, "Text", true), hardware);
        title.Margin = new Thickness(0, compact ? 9 : 19, 0, 0);
        var fps = T("0.0", compact ? 42 : 50, "Text", true);
        fps.FontFamily = new FontFamily("Segoe UI");
        var speed = V(0, H(7, Icon("gauge", "Accent", 15), T("实时处理速度", 13, "SecondaryText")),
            H(9, fps, T("FPS", 18, "SecondaryText", true)));
        speed.VerticalAlignment = VerticalAlignment.Center;
        var graph = Wave();
        clipTicks.Add(() =>
        {
            fps.Text = (service.Progress?.Speed ?? 0).ToString("0.0");
            graph.Opacity = service.Idle ? .12 : .9;
        });
        var meter = Col("185,*", speed, graph);
        meter.Height = compact ? 83 : 108;
        var drop = new Border
        {
            Background = C("Surface"),
            BorderBrush = C("Border"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 7, 8, 7),
            Child = Col("Auto,*,Auto", Icon("video", "SecondaryText", 21),
                Pad(T("拖入视频或文件夹，批量优化课程画面", 14, "SecondaryText"), 12),
                H(10, B("添加文件", () => _ = PickClips(false), "plus", "outline"),
                     B("添加文件夹", () => _ = PickClips(true), "folder", "primary")))
        };
        DragDrop.SetAllowDrop(drop, true);
        drop.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        drop.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            e.Handled = true;
            var files = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToArray();
            if (files?.Length > 0) _ = LoadClips(files);
        });

        var tabs = H(narrow ? 12 : 22);
        static int Tab(Batch batch) => batch.State() switch
        {
            ClipState.Running => 1,
            ClipState.Waiting => 2,
            ClipState.Finished => 3,
            _ => 4
        };
        for (int i = 0; i < ClipTabs.Length; i++)
        {
            int index = i;
            var tab = B(ClipTabs[i], () => { clipFilter = index; clipOffset = default; Draw(); });
            tab.Padding = new Thickness(1, 0);
            tab.Height = compact ? 49 : 60;
            tab.Content = H(6, T(ClipTabs[i], 14, i == clipFilter ? "Text" : "SecondaryText", i == clipFilter),
                T(service.Batches.Count(b => i == 0 || Tab(b) == i).ToString(), 12, "SecondaryText"));
            tabs.Children.Add(new Border
            {
                Child = tab,
                BorderThickness = new Thickness(0, 0, 0, 3),
                BorderBrush = i == clipFilter ? C("Accent") : Brushes.Transparent
            });
        }
        var rows = V(0);
        var list = Scroll(rows);
        var offset = clipOffset;
        list.ScrollChanged += (_, _) => clipOffset = list.Offset;
        void Populate()
        {
            rows.Children.Clear();
            if (clipTicks.Count > 1) clipTicks.RemoveRange(1, clipTicks.Count - 1);
            foreach (var batch in service.Batches.Where(b => (clipFilter == 0 || Tab(b) == clipFilter)
                && b.Title.Contains(clipQuery, StringComparison.OrdinalIgnoreCase)))
            {
                var row = BatchRow(service, batch);
                rows.Children.Add(row);
                if (batch.Id == revealBatch)
                {
                    row.Background = C("AccentSurface");
                    Dispatcher.UIThread.Post(() => row.BringIntoView(), DispatcherPriority.Loaded);
                    DispatcherTimer.RunOnce(() => { row.Background = null; if (revealBatch == batch.Id) revealBatch = null; }, TimeSpan.FromSeconds(2));
                }
            }
            if (rows.Children.Count == 0)
            {
                var blank = V(10, Icon("spark", "Paused", 38),
                    T(service.Batches.Count == 0 ? "添加视频开始优化" : "没有匹配的任务", 18, "Text", true),
                    T("原视频会保留，可先试优化 10 秒", 14, "SecondaryText"));
                foreach (var c in blank.Children) c.HorizontalAlignment = HorizontalAlignment.Center;
                rows.Children.Add(Pad(blank, 0, compact ? 34 : 88));
            }
        }
        var search = H(5);
        if (clipSearch)
        {
            var box = new TextBox { Width = 150, Text = clipQuery, PlaceholderText = "搜索任务" };
            box.TextChanged += (_, _) => { if (clipQuery == (box.Text ?? "")) return; clipQuery = box.Text ?? ""; Populate(); };
            search.Children.Add(box);
            Dispatcher.UIThread.Post(() => box.Focus());
        }
        search.Children.Add(B("", ToggleClipSearch, clipSearch ? "close" : "search", "muted", "搜索优化任务"));
        Populate();
        if (revealBatch == null) Dispatcher.UIThread.Post(() => list.Offset = offset, DispatcherPriority.Loaded);
        Control notice = service.Error != null
            ? Col("*,Auto", Wrap(service.Error, "Error"), B("重试存储", service.ResumeStorage, "retry", "outline"))
            : message.Length > 0 ? Wrap(message, "Error") : new Border();
        return Rows("Auto,Auto,Auto,Auto,Auto,*", title, meter, drop, notice, Line(Col("*,Auto", tabs, search)), list);
    }

    private Border BatchRow(OptimizationQueue service, Batch batch)
    {
        var state = batch.State();
        var done = batch.Files.Count(f => f.State == ClipState.Finished);
        var color = state == ClipState.Failed ? "Error" : state == ClipState.Running ? "Accent" : "SecondaryText";
        var title = B(batch.Title, () => _ = BatchDetails(batch));
        title.Content = T(batch.Title, 16, "Text", true);
        title.HorizontalContentAlignment = HorizontalAlignment.Left;
        title.Padding = new Thickness(0);
        var bar = ProgressStrip(state == ClipState.Failed ? "Error" : "Progress");
        var percent = T("", 12, "SecondaryText");
        var text = T("", 14, color, true);
        var note = T("", 12, "SecondaryText");
        var info = V(3, title, T($"{ClipModes[(int)batch.Settings.Mode]}   ·   {batch.Settings.Scale} 倍放大   ·   {done} / {batch.Files.Count} 个视频", 13, "SecondaryText"),
            Col("*,Auto", bar, Pad(percent, 8)));
        info.VerticalAlignment = VerticalAlignment.Center;
        var status = V(5, text, note);
        var failure = batch.Files.FirstOrDefault(f => f.Failure != null && f.State != ClipState.Finished)?.Failure;
        if (failure != null) ToolTip.SetTip(status, failure);
        status.VerticalAlignment = VerticalAlignment.Center;
        text.HorizontalAlignment = note.HorizontalAlignment = HorizontalAlignment.Right;
        double total = batch.Files.Sum(f => f.Input.Weight);
        double initial = batch.Files.Where(f => f.State == ClipState.Finished).Sum(f => f.Input.Weight);
        void Refresh()
        {
            var p = state == ClipState.Running ? service.Progress : null;
            double count = initial + (service.Current?.Input.Weight ?? 0) * (p?.Fraction ?? 0);
            bar.Value = count / total;
            percent.Text = $"{Math.Floor(bar.Value * 100)}%";
            text.Text = state switch
            {
                ClipState.Running => p?.Speed > 0 ? $"{p.Speed:F1} FPS" : p?.Stage ?? "准备中",
                ClipState.Finished => "已完成",
                ClipState.Waiting => "等待中",
                _ => "需处理"
            };
            note.Text = p?.Speed > 0 && batch.Files.All(f => f.Input.Fps > 0)
                ? "剩余约 " + EstimatedTime((total - count) / p.Speed)
                : state == ClipState.Failed ? failure == null ? "失败或已中断" : "点击标题查看原因" : p?.Stage;
        }
        Refresh();
        if (state == ClipState.Running) clipTicks.Add(Refresh);
        var action = state switch
        {
            ClipState.Waiting => B("优先", () => service.Prioritize(batch), "play", "outline"),
            ClipState.Failed => B("重试", () => service.Retry(batch), "retry", "outline"),
            ClipState.Finished => B("打开", () => Open(Path.GetDirectoryName(batch.Files[0].Target)!), "folder", "outline"),
            _ => B("详情", () => _ = BatchDetails(batch), "file", "outline")
        };
        var actions = H(2, action, B("", () => _ = BatchDetails(batch), "more", "muted", "优化任务详情"));
        var row = Col("Auto,*,126,Auto", ClipCover(batch.Files[0].Input, narrow ? 86 : 104), Pad(info, 16), Pad(status, 10), actions);
        row.MinHeight = compact ? 82 : 94;
        return Line(row);
    }

    private async Task BatchDetails(Batch batch)
    {
        var service = optimizations!;
        var list = V(4);
        var summary = T("");
        var scroller = Scroll(list);
        scroller.MaxHeight = Math.Clamp(Bounds.Height - 355, 200, 460);
        var labels = new Dictionary<WorkItem, TextBlock>();
        var folded = new HashSet<string>();
        Control? current = null;
        void Build()
        {
            labels.Clear();
            list.Children.Clear();
            foreach (var group in batch.Files.GroupBy(f => Path.GetDirectoryName(f.Input.Relative)!))
            {
                if (group.Key.Length > 0)
                {
                    var label = B(group.Key, () => { if (!folded.Add(group.Key)) folded.Remove(group.Key); Build(); },
                        folded.Contains(group.Key) ? "chev" : "down", "muted");
                    label.HorizontalAlignment = HorizontalAlignment.Left;
                    list.Children.Add(label);
                    if (folded.Contains(group.Key)) continue;
                }
                foreach (var f in group)
                {
                    var name = T(Path.GetFileName(f.Target), 13);
                    ToolTip.SetTip(name, f.Target);
                    var state = labels[f] = T("", 13, "SecondaryText");
                    var line = Line(Col("Auto,*,Auto,Auto", Icon("video"), Pad(name, 9), state,
                        B("", () => Open(Path.GetDirectoryName(f.Target)!), "folder", "muted", "打开所在目录")));
                    list.Children.Add(line);
                    if (f == service.Current) current = line;
                }
            }
            Refresh();
        }
        void Refresh()
        {
            summary.Text = $"已完成 {batch.Files.Count(f => f.State == ClipState.Finished)} / {batch.Files.Count} 个视频";
            foreach (var (f, label) in labels)
            {
                label.Text = f.State switch
                {
                    ClipState.Running when service.Progress is { } p => $"{p.Stage}  {p.Fraction:P0}  {p.Speed:F1} FPS",
                    ClipState.Failed => f.Failure ?? "处理失败",
                    ClipState.Finished => "已完成",
                    ClipState.Interrupted => f.Failure ?? "已中断，重试将从头处理",
                    _ => "等待中"
                };
                label.MaxWidth = 285;
                label.Foreground = C(f.State == ClipState.Failed ? "Error" : f.State == ClipState.Running ? "Accent" : "SecondaryText");
                ToolTip.SetTip(label, label.Text);
            }
        }
        Build();
        void Locate()
        {
            folded.Clear(); Build();
            Dispatcher.UIThread.Post(() => current?.BringIntoView(), DispatcherPriority.Loaded);
        }
        var running = batch.State() == ClipState.Running;
        var r = batch.Settings;
        var content = V(12, Wrap($"{ClipModes[(int)r.Mode]} · {r.Scale} 倍 · {ClipQuality[r.Quality]} · {(r.Hevc ? "H.265" : "H.264")} · {(r.Hardware ? "硬件" : "软件")}编码"), summary, scroller,
            H(8, B("定位当前", Locate, "gauge", "muted"), B("打开目录", () => Open(Path.GetDirectoryName(batch.Files[0].Target)!), "folder", "muted")));
        detailsTick = Refresh;
        Locate();
        var accepted = await Dialog(batch.Title, content, running ? "停止任务" : "移除记录", "关闭", Math.Min(730, Bounds.Width - 75));
        detailsTick = null;
        if (!accepted || closing) return;
        if (running != (batch.State() == ClipState.Running)) return;
        if (await Tell(running ? "停止当前优化？" : "移除任务记录？", running ? "已完成文件保留，重试将从头处理未完成视频。" : "保留原始文件和已有成品。", "确认") && running == (batch.State() == ClipState.Running))
            service.Remove(batch);
    }
}
