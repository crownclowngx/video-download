#:project ../src/VideoDownload/VideoDownload.csproj
#:package Avalonia.Headless@12.1.6
#:property PublishAot=false
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VideoDownload;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Providers.Bilibili;

AppBuilder
    .Configure<App>()
    .UseSkia()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .SetupWithoutStarting();
var cleanupScreens = Environment.GetEnvironmentVariable("SHILIU_SCREENS");
var dir = Directory.CreateTempSubdirectory("shiliu-desktop-").FullName;
var local = new LocalData(dir);
var workspace = new Workspace(new WorkspaceFile(local), new OutputStorage());
var samplePath = Path.Combine(Path.GetPathRoot(dir)!, "课程资料");
workspace.Data.Directory = samplePath;
var auth = new FixtureAuth();
var playback = new PlaybackResponses();
using var api = new BiliApi(playback);
var bandwidth = new Bandwidth();
var temporary = new TemporaryCleanup(workspace, new TemporaryDirectory());
var mediaTools = new MediaTools(local, workspace.Preferences);
var bili = new BiliSite(api, new BiliCatalog(api), new BiliTransfer(api, bandwidth, new OutputStorage()), mediaTools);
var partner = new FixtureAuth("partner");
var sampleSite = new FixtureSite(partner: partner, budget: bandwidth);
var sites = new Sites([sampleSite, new FixtureSite("second"), new FixtureSite("storage", partner), bili], [auth, partner]);
var queue = new DownloadQueue(sites, workspace, temporary, bandwidth);
var toolFixture = new ToolFixture();
var shelf = new VideoDownload.Manifests.ManifestLibrary(new ManifestFiles(local));
var window = new MainWindow(sites, queue, workspace, mediaTools, new InputResolver(sites), bandwidth, temporary,
    shelf, toolFixture);
window.Show();
void Spin(int ms = 100)
{
    var watch = System.Diagnostics.Stopwatch.StartNew();
    do
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(5);
    } while (watch.ElapsedMilliseconds < ms);
}
IEnumerable<T> Controls<T>()
    where T : Control =>
    window.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);
void Click(string label)
{
    Spin();
    var button =
        Controls<Button>()
            .FirstOrDefault(b => AutomationProperties.GetName(b) == label && b.IsEffectivelyEnabled)
        ?? throw new Exception("没有可用按钮 " + label);
    button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    Spin();
}
void WaitForDisplay(Func<bool> ready)
{
    var watch = System.Diagnostics.Stopwatch.StartNew();
    // RunJobs 只处理已入队工作，连接状态由 DispatcherTimer 轮询，需要运行事件循环。
    while (!ready() && watch.Elapsed < TimeSpan.FromSeconds(5))
    {
        using var slice = new CancellationTokenSource(100);
        Dispatcher.UIThread.MainLoop(slice.Token);
    }
}
void Expect(string text)
{
    Spin();
    if (!Controls<TextBlock>().Any(t => t.Text?.Contains(text) == true))
        throw new Exception(
            $"未显示 {text}。当前文案 "
                + string.Join(" ", Controls<TextBlock>().Select(t => t.Text))
        );
    Console.WriteLine("PASS " + text);
}
Expect("粘贴链接开始下载");
// 用独立的同名课程与已跳过附件验证历史操作，不依赖具体站点或真实磁盘文件。
{
    Job Archived(int id, string title, int day, int hour, params string[] paths) => new()
    {
        Id = new Guid(id, 0, 0, new byte[8]), Site = "test", Source = "sample-" + id,
        Title = title, Directory = samplePath, Finished = new DateTime(2026, 12, day, hour, 15, 0),
        Files = paths.Select(p => new Entry(new(new("test", p), Path.Combine(samplePath, p), new()))
        {
            State = p == "跳过.pdf" ? Status.Skipped : Status.Completed,
            Length = p == "跳过.pdf" ? 0 : (id + 1) * 10485760L
        }).ToList()
    };
    var one = Archived(1, "城市摄影 · 光影构图", 28, 16, "构图.mp4", "光圈.pdf", "跳过.pdf");
    var two = Archived(2, "计算机网络基础", 28, 10, "网络.mp4");
    var three = Archived(3, "旅行摄影 · 风光篇", 27, 16, "海岸.mp4", "光圈.pdf");
    var four = Archived(4, "现代建筑的空间与秩序", 27, 11, "建筑.mp4");
    var five = Archived(5, "深度学习经典论文选读", 27, 9, "跳过.pdf");
    workspace.Data.Jobs.AddRange([one, two, three, four, five]);
    void Hit(Control check, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        var point = check.TranslatePoint(new Point(check.Bounds.Width / 2, check.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left, modifiers);
        window.MouseUp(point, MouseButton.Left, modifiers);
        Spin();
    }
    void Press(PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
        Spin();
    }
    CheckBox Row(Job job) => Controls<CheckBox>().Single(c => AutomationProperties.GetName(c)?.EndsWith(job.Title) == true);
    Click("历史记录");
    Click("批量选择");
    Expect("已选 0 条");
    Hit(Row(five));
    Expect("所选记录没有已完成文件");
    Hit(Row(five));
    Hit(Row(one));
    Hit(Controls<TextBlock>().Single(t => t.Text == three.Title), RawInputModifiers.Shift);
    Expect("已选 3 条");
    var secondDay = Controls<CheckBox>().Single(c => c.Content as string == "2026 年 12 月 27 日");
    if (secondDay.IsChecked != null) throw new Exception("日期应为半选");
    window.MouseMove(new Point(5, 5));
    if (!string.IsNullOrWhiteSpace(cleanupScreens)) Capture(cleanupScreens, "history-batch");
    Hit(secondDay);
    Expect("已选 5 条");
    Hit(secondDay);
    Expect("已选 2 条");
    Press(PhysicalKey.Escape);
    if (!string.IsNullOrWhiteSpace(cleanupScreens)) Capture(cleanupScreens, "history-browse");
    Click("搜索");
    var historySearch = Controls<TextBox>().Single();
    historySearch.Text = "光圈";
    Expect("匹配文件 光圈.pdf");
    historySearch.Text = "摄影";
    Click("批量选择");
    Press(PhysicalKey.A, RawInputModifiers.Control);
    Expect("已选 2 条");
    Click("复制文件路径");
    Expect("已复制 3 个文件路径");
    var copied = window.Clipboard!.TryGetTextAsync().GetAwaiter().GetResult();
    if (copied != string.Join(Environment.NewLine, new[] { "构图.mp4", "光圈.pdf", "海岸.mp4" }
        .Select(p => Path.Combine(samplePath, p)))) throw new Exception("路径没有按顺序去重或包含跳过项");
    window.Width = 900;
    window.Height = 640;
    Click("切换主题");
    Expect("已选 2 条");
    if (!string.IsNullOrWhiteSpace(cleanupScreens)) Capture(cleanupScreens, "history-search-compact");
    Press(PhysicalKey.Delete);
    Expect("涉及 4 个已完成文件");
    if (!string.IsNullOrWhiteSpace(cleanupScreens)) Capture(cleanupScreens, "history-confirm-compact");
    Press(PhysicalKey.Escape);
    Expect("已选 2 条");
    var faultPath = Directory.CreateDirectory(local.Location("workspace.json.new"));
    Click("移除记录");
    Click("移除 2 条记录");
    Expect("未移除任何记录");
    Expect("已选 2 条");
    faultPath.Delete();
    Click("移除记录");
    var fresh = Archived(6, "城市摄影 · 光影构图", 29, 15, "新作.mp4");
    workspace.Data.Jobs.Add(fresh);
    queue.Save();
    Click("移除 2 条记录");
    Expect("已移除 2 条历史记录");
    if (!queue.Jobs.SequenceEqual([two, four, five, fresh])) throw new Exception("移除了搜索外或确认后出现的记录");
    Click("查看记录");
    Click("移除记录");
    Click("移除 1 条记录");
    Expect("没有匹配的记录");
    Click("清除搜索");
    Click("批量选择");
    Press(PhysicalKey.A, RawInputModifiers.Control);
    Click("移除记录");
    Expect("全部历史记录");
    Click("移除 3 条记录");
    Expect("还没有完成的下载");
    workspace.Data.Jobs.AddRange([one, two]);
    queue.Save();
    Click("批量选择");
    Press(PhysicalKey.A, RawInputModifiers.Control);
    Click("资源库");
    if (Controls<Button>().Any(b => AutomationProperties.GetName(b) is "批量选择" or "退出批量"))
        throw new Exception("历史操作出现在资源库");
    Click("历史记录");
    Click("批量选择");
    Expect("已选 0 条");
    Click("退出批量");
    workspace.Data.Jobs.Clear();
    queue.Save();
    Click("切换主题");
    window.Width = 1280;
    window.Height = 850;
    Click("下载队列");
    Console.WriteLine("PASS 历史按日期、跨组、搜索、剪贴板、失败重试、确认范围和单条移除");
}
// macOS 启动时不注入优化队列，保留工具入口和下载操作。
Click("工具");
Expect("Video2X 不可用");
if (Controls<Button>().Any(b => AutomationProperties.GetName(b) is "添加文件" or "添加文件夹"))
    throw new Exception("优化不可用时仍可添加视频");
Click("下载队列");
Expect("粘贴链接开始下载");
// 同一批模拟连接同时驱动速度曲线和数值。单文件分片只显示原文，不计算虚假字节进度。
{
    Expect("最近 30 秒");
    Expect("暂无传输");
    var submit = Controls<Button>().Single(b => AutomationProperties.GetName(b) == "解析链接");
    var arrow = submit.GetVisualDescendants().OfType<Viewbox>().Single();
    var point = submit.TranslatePoint(new Point(submit.Bounds.Width - 12, submit.Bounds.Height / 2), window)!.Value;
    window.MouseMove(point);
    WaitForDisplay(() => arrow.RenderTransform is Avalonia.Media.TranslateTransform { X: > 0 });
    if (arrow.RenderTransform is not Avalonia.Media.TranslateTransform { X: > 0 and <= 3.01 })
        throw new Exception("解析箭头没有在固定按钮内跟随");
    window.MouseMove(new Point(5, 5));
    WaitForDisplay(() => arrow.RenderTransform is Avalonia.Media.TranslateTransform { X: 0 });
    if (arrow.RenderTransform is not Avalonia.Media.TranslateTransform { X: 0, Y: 0 })
        throw new Exception("箭头移出后未复位");
    var tasks = new[] { "微分几何 · 第三讲　曲面的曲率", "流体力学 · 第七讲　边界层" }
        .Select((title, index) => new Job
        {
            Id = new Guid(index + 3, 0, 0, new byte[8]), Title = title, Source = "manual", Site = "test", Directory = dir,
            Files = [new(new(new("test", $"manual-video-{index}"), Path.Combine(dir, title + ".mp4"), new()))]
        }).ToArray();
    workspace.Data.Jobs.AddRange(tasks);
    queue.Pump();
    WaitForDisplay(() => tasks.All(j => j.Active?.Progress?.Speed > 0));
    var first = tasks[0].Files[0];
    var second = tasks[1].Files[0];
    first.Progress = new("分片 180/500 · 36.0%", 216 << 20, null, Recovery.Segment, 5.2 * 1048576);
    second.Progress = new("下载中", 312 << 20, 800 << 20, Recovery.Bytes, 3.32 * 1048576);
    WaitForDisplay(() => Controls<TextBlock>().Any(t => t.Text == 8.52.ToString("0.00")));
    Expect("分片 180/500 · 36.0%");
    Expect(8.52.ToString("0.00"));
    Expect("现在");
    if (!string.IsNullOrWhiteSpace(cleanupScreens))
    {
        // 仅导出基准图时采集完整时间窗，正式控件和测试共用窗口的 400 ms 定时器。
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < 31)
        {
            var t = clock.Elapsed.TotalSeconds;
            first.Progress = first.Progress with { Speed = (5.2 + 1.4 * Math.Sin(t * .81) + .5 * Math.Sin(t * 2.45)) * 1048576 };
            using var slice = new CancellationTokenSource(100);
            Dispatcher.UIThread.MainLoop(slice.Token);
        }
        Capture(cleanupScreens, "parallel-motion");
        window.Width = 900;
        window.Height = 640;
        Click("切换主题");
        Capture(cleanupScreens, "parallel-motion-compact");
        Click("切换主题");
        window.Width = 1280;
        window.Height = 850;
    }
    first.Progress = first.Progress with { Speed = 256 << 10 };
    second.Progress = second.Progress with { Speed = 0 };
    WaitForDisplay(() => Controls<TextBlock>().Any(t => t.Text == "KB/s"));
    Expect("256.0");
    Click(tasks[0].Title);
    Expect("定位当前");
    Expect(tasks[0].Title + ".mp4");
    Click("关闭");
    Click("全部暂停");
    WaitForDisplay(() => Controls<TextBlock>().Any(t => t.Text == "已停止传输"));
    Expect("已停止传输");
    Expect(0d.ToString("0.00"));
    foreach (var task in tasks)
    {
        var remove = queue.Remove(task);
        WaitForDisplay(() => remove.IsCompleted);
        remove.GetAwaiter().GetResult();
    }
}
// 真实按钮与异步取消。只用当前会话的可续传文档，避免其他任务掩盖批量状态。
{
    var entries = Enumerable.Range(1, 2).Select(i => new Entry(new(new("test", $"manual-{i}"),
        Path.Combine(dir, $"batch-{i}.pdf"), new()))).ToList();
    var documents = new Job { Id = Guid.Parse("00000005-3000-4010-8000-000000000001"),
        Site = "test", Title = "批量说明书", Directory = dir, Source = "manuals", Files = entries };
    workspace.Data.Jobs.Add(documents);
    bandwidth.Configure(16, 0, 1);
    queue.Pump();
    WaitForDisplay(() => Controls<TextBlock>().Any(t => t.Text == "1 个下载中 · 1 个等待连接"));
    Expect("1 个下载中 · 1 个等待连接");
    WaitForDisplay(() => Controls<TextBlock>().Any(t => t.Text == $"{.05:P1}"));
    Expect($"{.05:P1}");
    if (!string.IsNullOrWhiteSpace(cleanupScreens)) Capture(cleanupScreens, "parallel-queue");
    Click("进行中");
    Click("任务详情");
    Expect("batch-1.pdf");
    Expect("batch-2.pdf");
    Click("定位当前");
    Expect("等待连接");
    if (!string.IsNullOrWhiteSpace(cleanupScreens)) Capture(cleanupScreens, "parallel-details");
    bandwidth.Configure(16, 0, 8);
    WaitForDisplay(() => Controls<TextBlock>().Count(t => t.Text == "下载中") >= 2);
    if (Controls<TextBlock>().Count(t => t.Text == "下载中") < 2)
        throw new Exception("连接补位后明细未更新 " + string.Join(", ", entries.Select(e => e.Phase))
            + " " + string.Join(" ", Controls<TextBlock>().Select(t => t.Text)));
    WaitForDisplay(() => entries.All(e => e.Progress?.Speed > 0));
    var segmentText = $"分片 18/50 · {.36:P1}";
    entries[1].Progress = new(segmentText, 18 << 20, null, Recovery.Segment, 2 << 20);
    WaitForDisplay(() => Controls<TextBlock>().Any(t => t.Text == segmentText));
    Expect(segmentText);
    Expect("已接收 18.0 MB");
    Expect("2.0 MB/s");
    if (Controls<TextBlock>().Count(t => t.Text?.Contains("预计剩余") == true) != 1 ||
        !Controls<ProgressBar>().Any(b => b.IsIndeterminate))
        throw new Exception("只有已知字节总数的文件才应显示确定进度和剩余时间");
    if (!string.IsNullOrWhiteSpace(cleanupScreens)) Capture(cleanupScreens, "parallel-segments");
    Click("关闭");
    Click("全部");
    WaitForDisplay(() => Controls<TextBlock>().Any(t => t.Text == "3.0 MB/s"));
    Expect("3.0 MB/s");
    Expect($"{.05:P1}");
    window.Width = 900;
    window.Height = 640;
    Click("切换主题");
    Click("任务详情");
    Expect(segmentText);
    if (!string.IsNullOrWhiteSpace(cleanupScreens)) Capture(cleanupScreens, "parallel-segments-compact");
    Click("关闭");
    Click("切换主题");
    window.Width = 1280;
    window.Height = 850;
    Click("全部暂停");
    Expect("全部继续");
    if (entries.Any(e => e.State != Status.Paused)) throw new Exception("未完成批量暂停");
    Click("任务详情");
    Expect(segmentText);
    if (Controls<TextBlock>().Any(t => t.Text?.Contains("MB/s") == true && t.Text != "MB/s"))
        throw new Exception("已暂停文件仍显示速度");
    Click("重试");
    Click("关闭");
    if (entries.Count(e => e.State == Status.Running) != 1) throw new Exception("单项重试扩大范围");
    workspace.Preferences.FilesPerJob = 1;
    Click("全部继续");
    if (entries.Count(e => e.State == Status.Waiting) != 1 || documents.Active == null)
        throw new Exception("单槽任务继续后应等待补位");
    workspace.Preferences.FilesPerJob = 2;
    queue.Pump();
    Spin();
    if (entries.Any(e => e.State != Status.Running)) throw new Exception("混合任务未恢复剩余暂停项");
    Expect("全部暂停");
    Console.WriteLine("PASS 运行项异步暂停后按钮同步，重试一份后仍能全部继续");
    queue.Pause(documents);
    Spin(300);
    window.Width = 900;
    window.Height = 640;
    Click("切换主题");
    var lockFile = Directory.CreateDirectory(local.Location("workspace.json.new"));
    Click("继续");
    Expect("任务保存失败");
    if (documents.State != Status.Paused) throw new Exception("保存失败未回滚");
    Click("任务详情");
    Click("重试");
    if (!Controls<TextBlock>().Any(x => x.Text?.Contains("任务保存失败") == true
        && x.GetVisualAncestors().OfType<ContentControl>().Any(c => c.Name == "Modal")))
        throw new Exception("明细内未显示保存失败");
    lockFile.Delete();
    Click("重试");
    Click("关闭");
    if (Controls<TextBlock>().Any(x => x.Text?.Contains("任务保存失败") == true))
        throw new Exception("存储恢复后提示未解除");
    Click("全部暂停");
    Expect("全部继续");
    var removal = queue.Remove(documents);
    var wait = System.Diagnostics.Stopwatch.StartNew();
    while (!removal.IsCompleted && wait.Elapsed < TimeSpan.FromSeconds(5)) Spin(10);
    if (!removal.IsCompleted) throw new Exception("移除批量说明书超时");
    removal.GetAwaiter().GetResult();
    Click("切换主题");
    window.Width = 1280;
    window.Height = 850;
    Console.WriteLine("PASS 紧凑窗口恢复失败在任务行和明细内可见，再次恢复后清除提示");
}

Click("设置");
Click("外部工具");
Expect("Python 3.13.5");
Expect("Video2X 不可用");
if (Controls<Button>().Any(b => AutomationProperties.GetName(b) == "检查设备"))
    throw new Exception("优化不可用时仍可检测设备");
Click("检查更新");
Expect("可更新至");
if (!string.IsNullOrWhiteSpace(cleanupScreens)) Capture(cleanupScreens, "tools-dark");
Click("安装更新");
Click("取消");
Expect("可更新至");
Click("安装更新");
Click("确认安装更新");
Expect("上一版本");
Click("返回设置");
Expect("每个任务并发文件数");
Expect("单文件并发分块数");
Expect("资源并发核对数");
Expect("测试站点 并发文件上限");
if (!string.IsNullOrWhiteSpace(cleanupScreens)) Capture(cleanupScreens, "parallel-dark");
Expect("同时下载任务数");
if (Controls<TextBlock>().Any(t => t.Text == "全局最大下载连接数")) throw new Exception("高级设置应默认折叠");
Click("高级设置");
Expect("同一主机最大下载连接数");
var motion = Controls<CheckBox>().Single(b => b.Content as string == "减少界面动效（本次运行）");
foreach (var reduce in new[] { true, false })
{
    motion.IsChecked = reduce;
    motion.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    Spin();
    var parse = Controls<Button>().Single(b => AutomationProperties.GetName(b) == "解析链接");
    var icon = parse.GetVisualDescendants().OfType<Viewbox>().Single();
    if ((icon.RenderTransform is Avalonia.Media.TranslateTransform) == reduce)
        throw new Exception("切换减少动效后，解析按钮跟随状态未更新");
}
Console.WriteLine("PASS 减少动效可关闭和恢复箭头跟随");
if (!string.IsNullOrWhiteSpace(cleanupScreens)) Capture(cleanupScreens, "parallel-advanced");
SelectValue("20 个连接");
var hostLimit = Controls<ComboBox>().Single(c => AutomationProperties.GetName(c) == "同一主机最大下载连接数");
hostLimit.SelectedItem = "3 个连接";
Spin();
var restored = new Workspace(new WorkspaceFile(local), new OutputStorage()).Data;
if (restored.MaxDownloadConnections != 20 || restored.MaxConnectionsPerHost != 3)
    throw new Exception("独立连接限制没有持久化");
hostLimit.SelectedItem = "8 个连接";
SelectValue("16 个连接");
Click("高级设置");
var siteLimit = Controls<ComboBox>().Single(c => AutomationProperties.GetName(c) == "测试站点 并发文件上限");
siteLimit.SelectedItem = "4 个文件";
Spin();
if (workspace.Data.SiteDownloadLimits.GetValueOrDefault("test") != 4) throw new Exception("站点上限未保存");
siteLimit.SelectedItem = "2 个文件";
Spin();
SelectValue("3 个文件");
SelectValue("4 个分块");
SelectValue("6 个资源");
if (workspace.Data.FilesPerJob != 3 || workspace.Data.RangesPerFile != 4 || workspace.Data.InspectionParallel != 6)
    throw new Exception("并发选项未保存");
SelectValue("2 个文件");
SelectValue("2 个分块");
SelectValue("4 个资源");
SelectValue("3 个任务");
SelectValue("2 MB/s");
if (workspace.Data.Parallel != 3 || workspace.Data.Limit != 2 || bandwidth.MiB != 2)
    throw new Exception("下载预算没有更新");
Click("管理暂存文件");
Expect("暂无待清理");
if (!string.IsNullOrWhiteSpace(cleanupScreens))
    Capture(cleanupScreens, "temporary-dark");
Click("关闭");
Click("设置");
SelectValue("2 个任务");
SelectValue("不限速");
if (bandwidth.MiB != 0)
    throw new Exception("共享限速没有解除");
Click("完成");
workspace.Data.Directory = dir;
var input = Controls<TextBox>().First();
input.Focus();
input.Text = "sample";
Spin();
window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
Expect("1 节  ·  3 个文件");
Click("本章");
Expect("3 节  ·  7 个文件");
Click("整门课");
Expect("8 节  ·  17 个文件");
Click("当前节");
int queueNotifications = 0;
queue.Changed += () => queueNotifications++;
var oldTheme = workspace.Data.Dark;
Click("切换主题");
if (new Workspace(new WorkspaceFile(local), new OutputStorage()).Data.Dark == oldTheme) throw new Exception("切换主题未保存");
window.Width = 900;
window.Height = 640;
Expect("1 节  ·  3 个文件");
Click("存入资源库");
if (queueNotifications != 0 || new Workspace(new WorkspaceFile(local), new OutputStorage()).Data.Library.Count != 1)
    throw new Exception("切换主题或收藏错误触发了队列变更，或收藏未保存");
Console.WriteLine("PASS 主题与收藏独立保存，不通知队列调度");
Click("加入队列");
Spin(500);
if (queue.Jobs.Single().Finished == null)
    throw new Exception("队列未完成");
Click("历史记录");
Expect("演示课程");
Click("资源库");
Expect("演示课程");
workspace.Data.Directory = samplePath;
Click("选择下载内容");
Expect("1 节  ·  3 个文件");
Click("设置");
Click("外部工具");
Expect("上一版本");
if (!string.IsNullOrWhiteSpace(cleanupScreens)) Capture(cleanupScreens, "tools-compact");
Click("清理旧版");
Click("确认清理旧版");
Expect("可清理 0");
Click("回滚");
Click("确认回滚");
Expect("可更新至");
Click("返回设置");
if (!string.IsNullOrWhiteSpace(cleanupScreens)) Capture(cleanupScreens, "parallel-compact");
Expect("全部站点与账号");
Expect("合作站点");
var retired = new TemporaryOutput(Guid.NewGuid(), Path.Combine(dir, "completed.mp4"));
var privatePath = Directory.CreateDirectory(Path.Combine(dir, ".shiliu-" + retired.Id.ToString("N"), "video"));
File.WriteAllBytes(Path.Combine(privatePath.FullName, "input.ts"), new byte[24576]);
workspace.Data.PendingCleanup.Add(retired);
queue.Save();
Click("管理暂存文件");
Expect("待清理 1 项");
if (!string.IsNullOrWhiteSpace(cleanupScreens))
    Capture(cleanupScreens, "temporary-compact");
workspace.Data.Directory = dir;
Click("确认清理");
Expect("已释放");
if (Directory.Exists(privatePath.FullName) || new Workspace(new WorkspaceFile(local), new OutputStorage()).Data.PendingCleanup.Count != 0)
    throw new Exception("暂存清理未落盘");
Click("关闭");
Click("设置");

// 从已有选择进入账号管理。取消第一次验证，再允许第二次完成，确认只恢复发起位置。
Click("登录");
Expect("等待确认");
Click("稍后再说");
Expect("未登录");
Click("登录");
auth.Confirm();
Expect("演示账号");
Click("完成");
Expect("1 节  ·  3 个文件");
if (queue.Jobs.Count != 1)
    throw new Exception("登录后不应自动提交");
Click("下载队列");
void OpenMixed()
{
    Controls<TextBox>().First().Text = "mixed";
    Click("解析链接");
    Expect("2 场  ·  4 个文件");
}
void SelectValue(string text)
{
    var box = Controls<ComboBox>().First(c => c.Items.Cast<string>().Contains(text));
    box.SelectedItem = text;
    Spin();
}
void ConfigureMixed(string? captureBatch = null)
{
    OpenMixed();
    Click("更多媒体选项");
    if (Controls<TextBlock>().Any(t => t.Text is "视频清晰度" or "输出容器" or "视频编码"))
        throw new Exception("纯音频不应显示视频配置");
    SelectValue("FLAC");
    SelectValue("JSON");
    Click("逐项核对");
    Expect("支持 2 / 2 · 待确认 0");
    if (captureBatch != null)
        Capture(captureBatch, "batch-compact");
    SelectValue("2 · 第二场数据");
    SelectValue("CSV");
    Expect("单独设置 1 项");
    Expect("访谈录音.flac");
    Click("全部文件");
    Expect("第一场数据.json");
    Expect("第二场数据.csv");
    Expect("讲义.pdf");
    Click("关闭");
}
void Capture(string folder, string name)
{
    if (name.StartsWith("parallel-") || name.StartsWith("tools-"))
        foreach (var label in Controls<TextBlock>().Where(b => b.Text?.Contains(dir) == true))
            label.Text = label.Text!.Replace(dir, @"C:\示例");
    Spin(300);
    using var frame = window.CaptureRenderedFrame() ?? throw new Exception("未渲染");
    frame.Save(Path.Combine(folder, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
}
void CheckPreflight(string? screenshot = null)
{
    var before = queue.Jobs.Count;
    sampleSite.PauseAfter = 2;
    Click("加入队列");
    Expect("已核对 2 / 4 个文件");
    if (screenshot != null)
    {
        Expect("已用时");
        Capture(cleanupScreens!, screenshot);
    }
    Click("取消");
    sampleSite.PauseAfter = null;
    Expect("2 场  ·  4 个文件");
    if (queue.Jobs.Count != before) throw new Exception("取消核对不应加入队列");
}
if (Environment.GetEnvironmentVariable("SHILIU_SCREENS") is { Length: > 0 } screens)
{
    // 基准图只显示固定示例路径。结束预览后切回临时目录，所有队列写入仍在测试目录。
    workspace.Data.Directory = Path.Combine(Path.GetPathRoot(dir)!, "课程资料");
    ConfigureMixed(screens);
    Capture(screens, "outputs-compact");
    CheckPreflight("preflight-compact");
    Click("切换主题");
    window.Width = 1280;
    window.Height = 850;
    Capture(screens, "outputs-dark");
    CheckPreflight("preflight-dark");
    workspace.Data.Directory = dir;
    Click("取消");
}
ConfigureMixed();
CheckPreflight();
Click("恢复统一设置");
Click("全部文件");
Expect("第二场数据.json");
Click("关闭");
var existingPreferences = workspace.Data.ProfilePreferences.ToArray();
var blockedSnapshot = Directory.CreateDirectory(local.Location("workspace.json.new"));
Click("加入队列");
Expect("保存失败");
if (queue.Jobs.Any(j => j.Source == "mixed") || !existingPreferences.SequenceEqual(workspace.Data.ProfilePreferences)
    || queue.StorageError == null)
    throw new Exception("提交失败后仍保留任务或修改了偏好");
blockedSnapshot.Delete();
Click("关闭");
Expect("加入队列");
Click("加入队列");
Spin(600);
var batch = queue.Jobs.Single(j => j.Source == "mixed");
if (batch.Finished == null || !batch.Files.All(f => File.Exists(f.Output.Path))
    || batch.Files.Count(f => f.Output.Options.Format == "json") != 2)
    throw new Exception("实际文件与预览不一致");
Console.WriteLine("PASS 混合格式从选择到逐文件发布");
var phaseScreens = Environment.GetEnvironmentVariable("SHILIU_SCREENS");
if (!string.IsNullOrWhiteSpace(phaseScreens))
    workspace.Data.Directory = Path.Combine(Path.GetPathRoot(dir)!, "课程资料");
Controls<TextBox>().First().Text = "cross";
Click("解析链接");
Expect("请授权共享讲义");
Click("登录");
Expect("等待合作站点确认");
Click("稍后再说");
Click("加入队列");
Expect("登录 合作站点");
Click("返回修改");
Click("预览 共享讲义 讲义");
Expect("登录后预览");
if (!string.IsNullOrWhiteSpace(phaseScreens))
    Capture(phaseScreens, "preview-login-dark");
Click("登录 合作站点");
Expect("等待合作站点确认");
Click("稍后再说");
Expect("共享讲义.txt");
Click("预览 共享讲义 讲义");
Click("登录 合作站点");
partner.Confirm();
Expect("已授权预览 txt");
Click("关闭");
Expect("共享讲义.txt");
if (queue.Jobs.Count != 2)
    throw new Exception("预览登录后不应提交任务");
Console.WriteLine("PASS 跨站预览取消后保留选择，授权成功后按原格式恢复");
Click("返回");
Console.WriteLine("PASS 样本与预检使用同一授权站点，继承勾选不阻塞提交");
// 不同站点可各自使用同一局部来源。重试、存入资源库与再打开都按处理方隔离。
Controls<TextBox>().First().Text = "local-A\nlocal-B";
Click("解析链接");
Expect("站点甲资料");
Click("存入资源库");
Click("解析结果");
Click("重试");
Click("下一条");
Expect("站点乙资料");
Click("存入资源库");
if (workspace.Data.Library.Count(b => b.Source == "shared") != 2)
    throw new Exception("相同本地引用在不同站点应独立收藏");
Click("资源库");
var reopenPartner = Controls<Button>().Last(b => AutomationProperties.GetName(b) == "选择下载内容");
reopenPartner.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
Expect("站点乙资料");
Click("下载队列");
Console.WriteLine("PASS 同源字符串的跨站重试、收藏和重新打开互不覆盖");
partner.Logout();
Click("资源库");
Click("添加资源");
Controls<TextBox>().Last().Text = "收藏校内资料";
var beforeLogin = partner.Logins;
Click("解析并保存");
Expect("校内资料");
if (partner.Logins != beforeLogin + 1 || sites.All.ContainsKey("partner")
    || workspace.Data.Library.Single(b => b.Source == "library-private").Site != "test")
    throw new Exception("资源库未按独立授权方恢复分享入口");
Console.WriteLine("PASS 纯授权方完成登录，资源库按原请求解析并收藏");
Click("下载队列");
Controls<TextBox>().First().Text = "local-A\nprivate";
Click("解析链接");
Click("设置");
Click("重新登录");
Expect("演示账号");
Click("完成");
Click("下一条");
if (Controls<TextBlock>().Any(t => t.Text?.Contains("旧资料") == true))
    throw new Exception("待选目录仍显示旧身份内容");
Click("重新加载");
Expect("新资料");
Click("返回");
foreach (var action in new[] { "重新登录", "退出" })
{
    sampleSite.Failures.Enqueue(new IOException("资料暂不可用"));
    Controls<TextBox>().First().Text = "local-A\nprivate\nrecordings";
    Click("解析链接");
    Expect("站点甲资料");
    Click("返回");
    Click("设置");
    Click(action);
    if (action == "退出")
        Click("退出");
    Click("完成");
    Click("解析结果");
    Click("重试");
    Expect("访谈");
    Click("下一条");
    if (Controls<TextBlock>().Any(t => t.Text?.Contains("旧资料") == true))
        throw new Exception("离开选择器后仍展示旧身份的私人资料");
    Click("重新加载");
    Expect("新资料");
    Click("返回");
    Console.WriteLine($"PASS 离开选择页后{action}再重试，待选私人目录已失效");
}
Controls<TextBox>().First().Text = "recordings";
Click("解析链接");
Click("更多媒体选项");
if (Controls<ComboBox>().Any(c => c.Items.Cast<string>().Contains("主音轨")))
    throw new Exception("批量设置不应暴露资源专属音轨");
SelectValue("2 · 第二份录音");
SelectValue("主音轨");
Expect("单独设置 1 项");
Click("恢复统一设置");
Click("返回");
Console.WriteLine("PASS 统一设置隐藏具体音轨，单文件仍可选择与恢复");

// 保存真实的单文件覆盖，再从历史经历网络失败、跨站授权和授权目标变化。
workspace.Data.Directory = dir;
Controls<TextBox>().First().Text = "recordings";
Click("解析链接");
Click("更多媒体选项");
SelectValue("2 · 第二份录音");
SelectValue("主音轨");
Click("加入队列");
Spin(600);
var recorded = queue.Jobs.Single(j => j.Source == "recordings");
if (recorded.Finished == null || recorded.Files.Last().Output.Options.Media?.AudioTrack != "audio2-main")
    throw new Exception("历史录音没有保存原始音轨");
sampleSite.Failures.Enqueue(new IOException("临时失败"));
sampleSite.Failures.Enqueue(new LoginRequired("需要合作站点授权", "partner"));
sampleSite.Failures.Enqueue(new LoginRequired("需要录音站点授权", "test"));
Click("历史记录");
Click("再次下载");
Click("解析结果");
Click("重试");
Click("解析结果");
Expect("需要合作站点授权");
var partnerLogins = partner.Logins;
Click("登录后重试");
Click("解析结果");
Expect("需要录音站点授权");
if (partner.Logins != partnerLogins + 1)
    throw new Exception("未按最新授权来源登录");
var localLogins = auth.Logins;
Click("登录后重试");
// 两份历史文件都恢复自己的规格，只有第二份有指定音轨。
Expect("单独设置 2 项");
Click("更多媒体选项");
SelectValue("1 · 第一份录音");
if (Controls<ComboBox>().Any(c => c.SelectedItem as string == "主音轨"))
    throw new Exception("历史音轨串到了第一份录音");
SelectValue("2 · 第二份录音");
if (auth.Logins != localLogins + 1 || !Controls<ComboBox>().Any(c => c.SelectedItem as string == "主音轨"))
    throw new Exception("再次下载重试丢失原授权目标或音轨");
Console.WriteLine("PASS 历史重试刷新授权来源并恢复原文件音轨");
Click("下载队列");
void OpenBook()
{
    Controls<TextBox>().First().Text = "book";
    Click("解析链接");
    Click("更多媒体选项");
}
void EnableChapters()
{
    var chapters = Controls<CheckBox>().Single(c => c.Content as string == "写入章节");
    chapters.IsChecked = true;
    chapters.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    Spin();
}
if (!string.IsNullOrWhiteSpace(phaseScreens))
{
    workspace.Data.Directory = Path.Combine(Path.GetPathRoot(dir)!, "听书资料");
    OpenBook();
    EnableChapters();
    Capture(phaseScreens, "book-dark");
    Click("切换主题");
    window.Width = 900;
    window.Height = 640;
    Capture(phaseScreens, "book-compact");
    Click("切换主题");
    window.Width = 1280;
    window.Height = 850;
    Click("返回");
    workspace.Data.Directory = dir;
}
OpenBook();
EnableChapters();
SelectValue("仅视频");
if (Controls<CheckBox>().Any(c => c.Content as string == "写入章节"))
    throw new Exception("不支持章节的模式不应展示章节开关");
SelectValue("节省流量");
if (sampleSite.LastBook is not { Mode: MediaMode.Video, QualityLimit: 480, EmbedChapters: false })
    throw new Exception("画质显示名和稳定上限映射有误");
SelectValue("仅音频");
EnableChapters();
Click("加入队列");
Spin(500);
if (queue.Jobs.Single(j => j.Source == "book").Files.Single().Output.Options.Media
    is not { EmbedChapters: true, Mode: MediaMode.Audio, QualityLimit: 0 })
    throw new Exception("纯音频输出未正确保留章节");
Console.WriteLine("PASS 画质文案由来源提供，纯音频章节从选择到提交一致");
// 重新解析时能力变化。确认差异只修改当前会话，不能自动提交。
sampleSite.BookChapters = false;
if (!string.IsNullOrWhiteSpace(phaseScreens))
{
    workspace.Data.Directory = Path.Combine(Path.GetPathRoot(dir)!, "听书资料");
    Click("历史记录");
    Click("再次下载");
    Click("加入队列");
    Expect("原输出规格已变化");
    Capture(phaseScreens, "spec-change");
    Click("返回修改");
    Click("返回");
    Click("切换主题");
    window.Width = 900;
    window.Height = 640;
    Click("再次下载");
    Click("加入队列");
    Capture(phaseScreens, "spec-change-compact");
    Click("返回修改");
    Click("下载队列");
    OpenRadio();
    Capture(phaseScreens, "audio-container-compact");
    Click("切换主题");
    window.Width = 1280;
    window.Height = 850;
    Capture(phaseScreens, "audio-container");
    Click("返回");
    workspace.Data.Directory = dir;
}
Click("历史记录");
Click("再次下载");
Click("加入队列");
Expect("原输出规格已变化");
Expect("写入章节");
Click("返回修改");
Click("加入队列");
Click("采用当前规格并返回核对");
if (queue.Jobs.Count(j => j.Source == "book") != 1)
    throw new Exception("确认规格变化后不应自动入队");
Click("加入队列");
Expect("同名文件将另存");
Click("取消");
Click("下载队列");
Console.WriteLine("PASS 取消后继续提示章节差异，明确接受后再次核对");
void OpenRadio()
{
    Controls<TextBox>().First().Text = "radio";
    Click("解析链接");
    Click("更多媒体选项");
    SelectValue("AAC");
    SelectValue("Matroska");
    Expect("广播.mka");
}
OpenRadio();
Click("加入队列");
Spin(500);
if (queue.Jobs.Single(j => j.Source == "radio").Files.Single().Output.Options.Media
    is not { Audio: "AAC", Container: "mka", Mode: MediaMode.Audio })
    throw new Exception("纯音频容器与音频编码未独立保存");
Console.WriteLine("PASS 独立音频容器从选择到提交保留编码和后缀");
foreach (var shape in new[] { "self", "child" })
{
    var before = sampleSite.AppendixLoads;
    Controls<TextBox>().First().Text = shape;
    Click("解析链接");
    Expect("2 个文件");
    Click("全部文件");
    Expect("附录.txt");
    Click("关闭");
    if (sampleSite.AppendixLoads != before + 1)
        throw new Exception("不同正文位置的附录都应预取一次");
    Click("返回");
}
Console.WriteLine("PASS 正文挂在自身或子节点时，附录预取和清单一致");
// 同一引用、空选项、成品格式改变。检查取消与接受两条路径，避免仅比较空选项。
var pastMemo = new Job
{
    Title = "旧讲义", Source = "self", Site = sampleSite.Id, Directory = dir, Finished = DateTime.Now,
    Files = [new Entry(new(new(sampleSite.Id, "main"), Path.Combine(dir, "旧讲义.csv"), new())) { State = Status.Completed }],
};
workspace.Data.Jobs.Add(pastMemo);
Click("历史记录");
Click("再次下载");
Click("加入队列");
Expect(".csv → .pdf");
Click("返回修改");
Click("加入队列");
Expect(".csv → .pdf");
Click("采用当前规格并返回核对");
Expect("加入队列");
if (queue.Jobs.Count(j => j.Source == "self") != 1)
    throw new Exception("接受固定格式变化不应自动提交");
Click("下载队列");
workspace.Data.Jobs.Remove(pastMemo);
// 复用相同标识与后缀的新版配置仍然需要确认，接受后复核并保存当前作用域。
var pastExport = new Job
{
    Title = "旧导出", Source = "export", Site = sampleSite.Id, Directory = dir, Finished = DateTime.Now,
    Files = [new Entry(new(new(sampleSite.Id, "export"), Path.Combine(dir, "报告.csv"), new(Format: "standard"))
        { OptionScope = "test/test/data/previous" }) { State = Status.Completed }],
};
workspace.Data.Jobs.Add(pastExport);
Click("历史记录");
Click("再次下载");
Click("加入队列");
Expect("请确认当前选项「标准」");
if (!string.IsNullOrWhiteSpace(phaseScreens))
    Capture(phaseScreens, "export-scope");
Click("返回修改");
Click("加入队列");
Expect("请确认当前选项「标准」");
Click("采用当前规格并返回核对");
if (queue.Jobs.Count(j => j.Source == "export") != 1)
    throw new Exception("确认导出定义后不能自动提交");
Click("加入队列");
Spin(500);
if (queue.Jobs.Single(j => j.Source == "export" && j != pastExport).Files.Single().Output.OptionScope != "test/test/data/current")
    throw new Exception("再次提交没有保存当前导出定义");
Console.WriteLine("PASS 同名格式跨组需确认，接受后重新提交保存新组");
workspace.Data.Jobs.Remove(pastExport);
Controls<TextBox>().First().Text = "range";
Click("解析链接");
Click("待定位范围");
Click("全部文件");
Expect("1 个目标尚未定位");
Click("关闭");
Click("加入队列");
Expect("1 个目标尚未定位");
if (!string.IsNullOrWhiteSpace(phaseScreens))
    Capture(phaseScreens, "missing-scope");
Click("返回修改");
double TreeX(string name) => Controls<CheckBox>().Single(c => AutomationProperties.GetName(c) == name)
    .TranslatePoint(default, window)!.Value.X;
var firstX = TreeX("首份讲义");
Click("加载更多");
void CheckLoadedTree()
{
    Spin();
    if (TreeX("课程") >= TreeX("首份讲义") || TreeX("首份讲义") != TreeX("后续讲义")
        || Controls<Button>().Any(b => AutomationProperties.GetName(b) == "加载更多"))
        throw new Exception("末页应保留父行和两页子项的同级缩进，只移除加载更多");
}
CheckLoadedTree();
if (TreeX("首份讲义") != firstX) throw new Exception("翻页改变了原有子行缩进");
Click("折叠");
if (Controls<CheckBox>().Any(c => AutomationProperties.GetName(c) is "首份讲义" or "后续讲义"))
    throw new Exception("末页加载后父行无法折叠");
Click("展开");
CheckLoadedTree();
var originalSize = (window.Width, window.Height);
var originalTheme = window.ActualThemeVariant;
foreach (var (theme, width, height) in new[] {
    (Avalonia.Styling.ThemeVariant.Dark, 1280, 850),
    (Avalonia.Styling.ThemeVariant.Light, 900, 640) })
{
    if (window.ActualThemeVariant != theme) Click("切换主题");
    (window.Width, window.Height) = (width, height);
    CheckLoadedTree();
}
if (window.ActualThemeVariant != originalTheme) Click("切换主题");
(window.Width, window.Height) = originalSize;
Console.WriteLine("PASS 加载末页后保留父行、子项缩进及折叠展开操作");
Click("全部文件");
Expect("后续讲义.pdf");
if (Controls<TextBlock>().Any(t => t.Text?.Contains("目标尚未定位") == true))
    throw new Exception("手动展开后未移除范围提示");
Click("关闭");
Click("返回");
Console.WriteLine("PASS 快捷范围缺失时清单与预检一致，手动定位后解除提示");
// 同一窗口切换到真实 B 站适配器，HTTP 固定响应，无需下载或授权。
{
    var file = local.Location("chapter.json");
    File.WriteAllText(file, """
        {"schemaVersion":1,"id":"course","title":"本地课程","items":[
          {"id":"series","type":"group","title":"课程章节","url":"https://example.org/course",
           "mainlandUrl":"https://www.bilibili.com/video/BV1xx411c7mD?p=2","children":[
             {"id":"page","type":"link","title":"课程说明","url":"https://example.org/about",
              "mainlandUrl":"https://www.bilibili.com/video/BV1xx411c7mD"}]}]}
        """);
    var chapter = shelf.Open(file);
    Click("资源库");
    Click("阅读");
    Click("展开 课程章节");
    Click("大陆优先");
    Click("从大陆链接下载 课程章节");
    Expect("1 P  ·  2 个文件");
    Expect("02 第二节");
    Click("整条视频");
    Click("核对所选文件");
    Expect("2 P  ·  4 个文件");
    Click("全部文件");
    Expect("课程章节" + Path.DirectorySeparatorChar);
    Click("关闭");
    Click("返回清单");
    Click("从大陆链接下载 课程说明");
    Click("核对所选文件");
    Expect("2 P  ·  4 个文件");
    Click("返回清单");
    Click("下载队列");
    shelf.Remove(chapter);
    Console.WriteLine("PASS 章节与参考网页分别进入原站点选择器，定位指定 P 或整条视频，保留章节路径");
}
if (!string.IsNullOrWhiteSpace(phaseScreens))
    workspace.Data.Directory = Path.Combine(Path.GetPathRoot(dir)!, "视频资料");
Controls<TextBox>().First().Text = "分享视频 https://m.bilibili.com/video/BV1xx411c7mD?p=2，\n无法解析";
Click("解析链接");
Expect("1 P  ·  2 个文件");
Expect("1 条解析失败");
Click("解析结果");
Expect("无法解析");
Click("重试");
Expect("1 P  ·  2 个文件");
Click("更多媒体选项");
SelectValue("MKV");
Expect("02 第二节.mkv");
SelectValue("仅音频");
SelectValue("FLAC");
Expect("02 第二节.flac");
Click("全部文件");
Expect("02 第二节.srt");
Click("关闭");
SelectValue("仅视频");
Expect("02 第二节.mkv");
SelectValue("最高 720p");
Click("整条视频");
Click("核对所选文件");
Expect("2 P  ·  4 个文件");
Click("逐项核对");
Expect("支持 2 / 2");
Click("全部文件");
Expect("01 第一节.mkv");
Expect("01 第一节.srt");
Click("关闭");
window.Width = 1280;
window.Height = 850;
Click("展开全部");
SelectValue("ASS");
Click("预览 第一节 字幕");
Expect("[Events]");
Click("关闭");
if (!string.IsNullOrWhiteSpace(phaseScreens))
{
    window.Width = 1280;
    window.Height = 850;
    if (window.ActualThemeVariant != Avalonia.Styling.ThemeVariant.Dark)
        Click("切换主题");
    Capture(phaseScreens, "phase-a-dark");
    Click("切换主题");
    window.Width = 900;
    window.Height = 640;
    Capture(phaseScreens, "phase-a-compact");
}
workspace.Data.Directory = dir;
window.Width = 1280;
window.Height = 850;
if (window.ActualThemeVariant != Avalonia.Styling.ThemeVariant.Dark)
    Click("切换主题");
Click("返回");
Controls<TextBox>().First().Text = "https://www.bilibili.com/cheese/play/ep730";
Click("解析链接");
Expect("示例课程");
Expect("免费课时");
Expect("1 课时");
Click("全部文件");
Expect("01 免费课时.mp4");
Click("关闭");

Click("返回");
Controls<TextBox>().First().Text = "au101";
Click("解析链接");
Expect("示例单曲");
Expect("1 首");
Click("全部文件");
Expect("示例单曲.m4a");
Click("关闭");
Click("切换主题");
window.Width = 900;
window.Height = 640;
Click("返回");
Controls<TextBox>().First().Text = "av200";
Click("解析链接");
Expect("分支示例");
Expect("秘密通道");
Click("展开全部");
if (playback.EdgeLoads != 0)
    throw new Exception("展开全部不应加载互动分支");
Click("展开");
Expect("下载此路径的片段");
if (playback.EdgeLoads != 1)
    throw new Exception("手动展开应只读取当前分支");
if (!string.IsNullOrWhiteSpace(phaseScreens))
    Capture(phaseScreens, "phase-b-compact");
Console.WriteLine("PASS 新入口使用同一选择器，互动分支按需显示");
Click("返回");
workspace.Data.Directory = dir;
Click("下载队列");
Controls<TextBox>().First().Text = "manuals";
Click("解析链接");
Expect("核对可用选项");
void CheckUnpublished()
{
    Expect("尚未发布");
    var pending = Controls<CheckBox>().Single(x => AutomationProperties.GetName(x) == "下期文档");
    if (pending.IsEffectivelyEnabled || pending.IsChecked != false)
        throw new Exception("只有排期的条目不可勾选");
    Click("下期文档");
    Expect("3 个文件");
}
CheckUnpublished();
Click("切换主题");
window.Width = 1280;
window.Height = 850;
CheckUnpublished();
Console.WriteLine("PASS 深浅色与紧凑窗口的未发布条目禁用且不计入文件数");
if (sampleSite.ManualChecks != 0) throw new Exception("打开说明书目录不应等待样本解析");
Click("加入队列");
Spin(400);
var manuals = queue.Jobs.Last();
if (manuals.Files.Count(f => f.State == Status.Running) != 2 || sampleSite.ManualChecks != 3)
    throw new Exception("三份说明书必须分别预检，两份同时启动");
WaitForDisplay(() => Controls<TextBlock>().Any(t => t.Text == "2 个下载中"));
Expect("2 个下载中");
queue.Pause(manuals);
Spin(300);
if (manuals.Files.Any(f => f.State != Status.Paused)) throw new Exception("未暂停全部说明书");
Console.WriteLine("PASS 说明书延后样本，提交逐项核对，双文件同时传输并整组暂停");
window.Close();
Directory.Delete(dir, true);

/// <summary>
/// 测试只模拟站点确认事件，无需二维码或外部账号。界面仍使用生产环境的登录协调流程。
/// </summary>
sealed class FixtureAuth(string site = "test") : IAuthProvider
{
    public string Site => site;
    public string Name => Site == "partner" ? "合作站点" : "测试站点";
    public string Method => "站点授权";
    public string? Account { get; private set; }
    private readonly TaskCompletionSource approved = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    public void Confirm() => approved.SetResult();
    public int Logins { get; private set; }

    public async Task Login(IProgress<LoginStep> steps, CancellationToken ct)
    {
        Logins++;
        steps.Report(new LoginStep(Site == "partner" ? "等待合作站点确认" : "等待确认"));
        await approved.Task.WaitAsync(ct);
        Account = "演示账号";
    }

    public Task<bool> Validate(CancellationToken token) => Task.FromResult(Account != null);

    public void Logout() => Account = null;
}

sealed class FixtureSite(string site = "test", FixtureAuth? partner = null, ITransferBudget? budget = null) : ISite
{
    public int? DefaultDownloadLimit => Id == "test" ? 2 : null;
    public bool SupportsParallelDownloads => Id == "test";
    public int ManualChecks { get; private set; }
    public int? PauseAfter { get; set; }
    public string Id => site;
    public string Name => Id == "second" ? "第二站点" : "测试站点";

    private bool firstAttempt = true;
    public Queue<Exception> Failures { get; } = [];
    public MediaOptions? LastBook { get; private set; }
    public int AppendixLoads { get; private set; }
    public bool BookChapters { get; set; } = true;
    public bool Matches(string input) => Id == "test" ? input is "manuals" or "range" or "export" or "self" or "child" or "sample" or "mixed" or "cross" or "local-A" or "private" or "recordings" or "book" or "radio"
        : Id == "second" && input == "local-B";

    public IEnumerable<string> ExtractInputs(string text) =>
        Id == "test" && text == "收藏校内资料" ? ["library-private"] : [];

    public Task<Catalog> Resolve(string input, CancellationToken ct)
    {
        if (input == "manuals")
        {
            var guides = new Node("guides", "说明书");
            guides.Children.Add(new("upcoming", "下期文档") { Note = "尚未发布" });
            for (int i = 0; i < 3; i++)
                guides.Children.Add(new Node($"doc-{i}", $"文档 {i}")
                {
                    File = new(Id, $"manual-{i}", "说明书", "pdf", $"m{i}", "份", "manual")
                    {
                        DeferSample = true, Profile = new("manual", Formats: [new("pdf", "文档", "pdf")])
                    }
                });
            return Task.FromResult(new Catalog(Id, "说明书", input, null, guides, null, [guides.Id], [], []));
        }
        if (input is "self" or "child")
        {
            Resource main = new(Id, "main", "讲义", "pdf", "", "", "main");
            Resource appendix = new(Id, "appendix", "附录", "txt", "", "", "appendix");
            var heading = new Node("heading", "讲义")
            {
                File = input == "self" ? main : null,
                OptionalTypes = [new(appendix.Kind, "附录")],
                LoadPage = _ =>
                {
                    AppendixLoads++;
                    return Task.FromResult(new ChildPage([new Node("a", "附录") { File = appendix }]));
                },
            };
            if (input == "child")
                heading.Children.Add(new("m", "讲义") { File = main });
            return Task.FromResult(new Catalog(Id, "讲义", input, null, heading, null, [heading.Id], [], []));
        }
        if (input == "library-private")
        {
            if (partner?.Account == null)
                throw new LoginRequired("校内资料需要授权", "partner");
            return Task.FromResult(new Catalog(Id, "校内资料", input, null, new("docs", "资料"), null, [], [], []));
        }
        if (input == "private")
        {
            var sequence = 0;
            var folder = new Node("private", "私人目录")
            {
                LoaderSite = Id, RefreshOnIdentityChange = true,
                LoadPage = _ => Task.FromResult(new ChildPage([new Node("file", ++sequence == 1 ? "旧资料" : "新资料")
                    { File = new(Id, "local", "资料", "txt", "", "", "doc") }])),
            };
            return Load();
            async Task<Catalog> Load()
            {
                await folder.Expand(ct);
                return new(Id, folder.Title, input, null, folder, null, [], [], []);
            }
        }
        if (input == "radio")
        {
            var radio = new Node("radio", "广播")
            {
                File = new Resource(Id, "radio", "节目录音", "m4a", "1", "期", "radio")
                {
                    Profile = new("radio", Media: new([new(MediaMode.Audio, Containers: [
                        new("m4a", "M4A", "m4a"), new("mka", "Matroska", "mka")])])),
                },
            };
            return Task.FromResult(new Catalog(Id, "电台", input, null, radio, null, [radio.Id], [], []));
        }
        if (input == "book")
        {
            var book = new Node("book", "有声书")
            {
                File = new Resource(Id, "book", "读物", "m4a", "book", "本", "book")
                {
                    Profile = new(BookChapters ? "book" : "plain", Media: new([new(MediaMode.Audio, CanEmbedChapters: BookChapters),
                        new(MediaMode.Video, Containers: [new("mp4", "MP4", "mp4")])])),
                },
            };
            return Task.FromResult(new Catalog(Id, book.Title, input, null, book, null, [book.Id], [], []));
        }
        if (input == "recordings")
        {
            if (Failures.TryDequeue(out var error))
                throw error;
            var group = new Node("group", "访谈");
            var file = new Resource(Id, "audio1", "录音", "m4a", "", "", "sound")
                { Profile = new("recordings", Media: new([new(MediaMode.Audio)])) };
            group.Children.Add(new("first", "第一份录音") { File = file });
            group.Children.Add(new("second", "第二份录音") { File = file with { Key = "audio2" } });
            return Task.FromResult(new Catalog(Id, group.Title, input, null, group, null, [group.Id], [], []));
        }
        if (input is "local-A" or "local-B" or "shared")
        {
            if (input == "local-B" && firstAttempt)
            {
                firstAttempt = false;
                throw new IOException("模拟重试");
            }
            var title = Id == "test" ? "站点甲资料" : "站点乙资料";
            var item = new Node("entry", title) { File = new(Id, "doc", "文档", "txt", "", "", "doc") };
            return Task.FromResult(new Catalog(Id, title, "shared", null, item, null, ["entry"], [], []));
        }
        if (input == "cross")
        {
            var rootNode = new Node("archive", "跨站资料");
            rootNode.Children.Add(new("remote", "共享讲义")
            {
                File = new Resource("storage", "remote", "讲义", "txt", "", "", "data")
                    { Previewable = true, Profile = new("remote", Formats: [new("txt", "文本", "txt")]) },
            });
            rootNode.Children.Add(new("explore", "可选路径")
            {
                LoadOnlyOnDemand = true,
                LoadPage = _ => throw new Exception("不应请求未探索路径"),
            });
            return Task.FromResult(new Catalog(Id, rootNode.Title, input, null, rootNode, null, ["archive"], [], []));
        }
        if (input == "range")
        {
            Node Handout(string key, string title) => new(key, title)
            {
                File = new(Id, key, "讲义", "pdf", "", "", "paper"),
            };
            var course = new Node("course", "课程")
            {
                Children = { Handout("first", "首份讲义") },
                LoadPage = _ => Task.FromResult(new ChildPage([Handout("later", "后续讲义")])),
            };
            return Task.FromResult(new Catalog(Id, course.Title, input, null, course, null, ["first"],
                [new("待定位范围", "first", "later")], []));
        }
        if (input == "export")
        {
            var report = new Node("report", "报告")
            {
                File = new Resource(Id, "export", "报表", "csv", "", "", "data")
                    { Profile = new("current", Formats: [new("standard", "标准", "csv")]) },
            };
            return Task.FromResult(new Catalog(Id, report.Title, input, null, report, null, [report.Id], [], []));
        }
        if (input == "mixed")
        {
            var group = new Node("group", "学术会议 · 公开资料");
            var table = new Resource(Id, "first", "数据表", "csv", "1", "场", TypeId: "data")
            {
                Profile = new("table", Formats: [new("csv", "CSV", "csv"), new("json", "JSON", "json")]),
            };
            var sound = new Resource(Id, "record", "录音", "m4a", "1", "场", TypeId: "audio")
            {
                Profile = new("audio", Media: new([new(MediaMode.Audio,
                        NativeFiles: [new("AAC", "AAC", "m4a"), new("FLAC", "FLAC", "flac")])])),
            };
            group.Children.AddRange([
                new("record", "访谈录音") { File = sound },
                new("first", "第一场数据") { File = table },
                new("second", "第二场数据") { File = table with { Key = "second", CountId = "2" } },
                new("pdf", "讲义") { File = new Resource(Id, "handout", "讲义", "pdf", "2", "场", TypeId: "handout") },
            ]);
            return Task.FromResult(new Catalog(Id, group.Title, input, null, group, null, ["group"], [], []));
        }
        var root = new Node("root", "演示课程") { Folder = "root" };
        for (int group = 0; group < 2; group++)
        {
            var chapter = new Node("c" + group, "章" + group) { Folder = "chapter" };
            root.Children.Add(chapter);
            for (int i = 0; i < (group == 0 ? 3 : 5); i++)
            {
                var id = chapter.Id + "-" + i;
                var section = new Node(id, "课时 " + i) { Number = (i + 1).ToString("D2") };
                chapter.Children.Add(section);
                foreach (
                    var ext in id == "c0-1" ? new[] { "txt", "pdf", "csv" } : new[] { "txt", "pdf" }
                )
                    section.Children.Add(
                        new Node(id + ext, section.Title)
                        {
                            File = new Resource(Id, id + ext, ext, ext, id, "节", TypeId: ext),
                        }
                    );
            }
        }
        return Task.FromResult(
            new Catalog(
                Id,
                root.Title,
                input,
                null,
                root,
                "c0-1",
                ["c0-1"],
                [new("当前节", "c0-1"), new("本章", "c0"), new("整门课", "root")],
                [new("root", "课程目录"), new("chapter", "按章保存")]
            )
        );
    }

    public Task<FilePreview?> Preview(Resource file, Options options, CancellationToken ct) =>
        partner?.Account == null ? throw new LoginRequired("预览讲义需要合作站点授权", "partner")
            : Task.FromResult<FilePreview?>(new("已授权预览 " + options.Format));

    public Task<Availability> Inspect(Resource file, Options options, CancellationToken ct)
    {
        if (file.TypeId == "manual") ManualChecks++;
        if (PauseAfter == 0) return new TaskCompletionSource<Availability>().Task.WaitAsync(ct);
        if (PauseAfter != null) PauseAfter--;
        if (file.Key == "radio")
            return Task.FromResult(new Availability(Media: new(Audio: ["AAC"])));
        if (file.Key == "book")
        {
            LastBook = options.Media;
            return Task.FromResult(new Availability(Media: new(Qualities: [new(480, "节省流量")])));
        }
        return file.TypeId == "sound" ? Task.FromResult(new Availability(Media: new(AudioTracks:
            [new(file.Key + "-main", "主音轨"), new(file.Key + "-alt", "备用音轨")]))) :
        file.Key == "remote" ? throw new LoginRequired("请授权共享讲义", "partner")
            : Task.FromResult(new Availability());
    }

    public async Task Download(
        Output output,
        string work,
        bool restart,
        IProgress<Transfer> progress,
        CancellationToken ct
    )
    {
        if (!output.File.Key.StartsWith("manual-"))
        {
            await File.WriteAllTextAsync(output.Path, "test", ct);
            return;
        }
        using var lease = await budget!.Acquire("manual.example", ct);
        progress.Report(new("传输中", 10 << 20, 100 << 20, Recovery.Bytes, 1 << 20));
        await Task.Delay(Timeout.Infinite, ct);
    }
}


sealed class PlaybackResponses : HttpMessageHandler
{
    private static string Fixture([System.Runtime.CompilerServices.CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "fixtures", "bilibili", "phase-b.json");
    private static readonly System.Text.Json.Nodes.JsonNode Phase =
        System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Fixture()))!;
    public int EdgeLoads { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri!.AbsolutePath == "/sub.json")
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"body":[{"from":0,"to":1,"content":"用于离线回归的字幕"}]}"""),
            });
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        var data = request.RequestUri!.AbsolutePath switch
        {
            "/pugv/view/web/season/v2" => Phase["course"]!.ToJsonString(),
            "/audio/music-service-c/web/song/info" => Phase["music"]!.ToJsonString(),
            "/audio/music-service-c/web/url" =>
                """{"type":1,"size":60000,"cdns":["https://fixtures.bilivideo.com/song.m4a"]}""",
            "/x/stein/edgeinfo_v2" when query["edge_id"] == "0" => Phase["start"]!.ToJsonString(),
            "/x/stein/edgeinfo_v2" => Edge(),
            "/x/web-interface/view" when query["aid"] == "200" => Phase["interactive"]!.ToJsonString(),
            "/x/web-interface/view" => """
                {"aid":1,"bvid":"BV1xx411c7mD","title":"公开课程","pic":"https://i0.hdslb.com/cover.jpg",
                 "pages":[{"cid":11,"part":"第一节","page":1},{"cid":12,"part":"第二节","page":2}]}
                """,
            "/x/web-interface/nav" =>
                """{"wbi_img":{"img_url":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.png","sub_url":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.png"}}""",
            "/x/player/wbi/v2" => """
                {"interaction":{"graph_version":1},"subtitle":{"subtitles":[{"lan":"zh","lan_doc":"中文","subtitle_url":"https://test.hdslb.com/sub.json"}]}}
                """,
            "/pugv/player/web/playurl" or "/x/player/wbi/playurl" => """
                {"dash":{"duration":10,"video":[
                  {"id":64,"codecs":"avc1","width":1280,"height":720,"frameRate":"30000/1001","bandwidth":900000,"baseUrl":"https://test.bilivideo.com/v"}],
                  "audio":[{"id":1,"codecs":"mp4a","bandwidth":128000,"baseUrl":"https://test.bilivideo.com/a"}],
                  "flac":{"audio":{"id":2,"codecs":"flac","baseUrl":"https://test.bilivideo.com/f"}}}}
                """,
            _ => throw new InvalidOperationException(request.RequestUri.AbsolutePath),
        };
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""{"code":0,"data":""" + data + "}"),
        });
    }

    private string Edge()
    {
        EdgeLoads++;
        return Phase["edge"]!.ToJsonString();
    }
}

sealed class ToolFixture : IExtractionManagement
{
    private bool installed, checkedFeed;
    private int old = 1;
    public bool HasUpdate => checkedFeed && !installed;
    private static readonly ToolUpdate Next = new("2026.12.12", "0.9.0", new DateTimeOffset(2026,12,19,12,0,0,TimeSpan.Zero));
    public Task<ToolUpdate> Check(bool force, CancellationToken ct)
    {
        if (force) checkedFeed = true;
        return Task.FromResult(Next);
    }
    public Task<ExtractionStatus> Inspect(CancellationToken ct) => Task.FromResult(new ExtractionStatus(
        @"D:\拾流\tools\extraction", false, new(installed ? Next.Resolver : "2026.11.1", "0.9.0", "3.13.5", "v24.8.0"),
        installed ? "2026.11.1 · EJS 0.9.0" : null, installed ? old : 0, checkedFeed ? Next : null, @"D:\示例"));
    public Task Select(string? directory, CancellationToken ct) => Task.CompletedTask;
    public Task Install(ToolUpdate expected, CancellationToken ct) { installed = true; return Task.CompletedTask; }
    public Task Rollback(CancellationToken ct) { installed = false; return Task.CompletedTask; }
    public int Clean() { old = 0; return 1; }
}
