using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using VideoDownload.Infrastructure.Video2X;
using VideoDownload.Optimization;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    private string? setupError;
    private string? setupProgress;
    private bool pickingVideoTool;
    private event Action? SetupChanged;

    private static Control OptimizationUnavailable() =>
        V(6, T("Video2X 不可用", 16, "Text", true), T("当前平台暂不支持视频优化。", 13, "SecondaryText"));

    private Control OptimizationSettings() => optimizations == null ? OptimizationUnavailable()
        : V(8, Line(T("视频优化 · Video2X", 14, "Text", true), true), VideoSetup(true));

    private Control InstallationPage()
    {
        var title = T("视频优化", compact ? 21 : 24, "Text", true);
        title.Margin = new Thickness(0, compact ? 14 : 26, 0, 0);
        var intro = V(12,
            H(12, Icon("spark", "Accent", 30),
                T(deviceError == null ? "安装 Video2X 组件" : "检查 Video2X 组件", 22, "Text", true)),
            Wrap("提升课程、板书和真人视频的清晰度。视频在本机处理，原文件会保留。"));
        var body = V(compact ? 16 : 24, intro, VideoSetup(false));
        body.MaxWidth = 560;
        body.Margin = new Thickness(0, compact ? 22 : 76, 0, 20);
        return Rows("Auto,*", title, Scroll(body));
    }

    private async Task CheckEngine(Func<CancellationToken, Task<Engine>>? change = null, string? progress = null)
    {
        if (checkingDevice || optimizations == null || closing) return;
        if (change != null && (!optimizations.Idle || optimizations.Batches.Any(b => b.State() == ClipState.Waiting)))
        {
            setupError = "请等待优化结束后再更换组件。";
            SetupChanged?.Invoke();
            return;
        }
        checkingDevice = true;
        setupError = null;
        setupProgress = progress ?? "正在检查组件和显卡…";
        SetupChanged?.Invoke();
        await Task.Yield();
        try
        {
            engine = change == null ? await optimizations.Processor.Inspect(null, lifetime.Token)
                : await change(lifetime.Token);
            deviceError = null;
        }
        catch (Exception ex)
        {
            setupError = LocalData.Reason(ex);
            if (change == null)
            {
                engine = null;
                deviceError = setupError;
            }
        }
        finally
        {
            checkingDevice = false;
            setupProgress = null;
            SetupChanged?.Invoke();
            OptimizationChanged();
        }
    }

    private Control VideoSetup(bool inSettings)
    {
        var processor = optimizations!.Processor;
        var panel = V(8);
        panel.Background = Brushes.Transparent;
        void Fail(string text) { setupError = text; SetupChanged?.Invoke(); }
        async Task Download(string url)
        {
            try
            {
                if (!await Launcher.LaunchUriAsync(new Uri(url))) Fail("无法打开浏览器，请检查系统默认浏览器。");
            }
            catch (Exception) { Fail("无法打开浏览器，请检查系统默认浏览器。"); }
        }
        Task Import(string path) => CheckEngine(ct => processor.Import(path, ct), "正在校验并解压安装包，随后检查显卡…");
        Task Select(string? path) => CheckEngine(ct => processor.SelectDirectory(path, ct));
        async Task Pick(bool zip)
        {
            if (pickingVideoTool || checkingDevice) return;
            pickingVideoTool = true;
            try
            {
                if (zip)
                {
                    var files = await StorageProvider.OpenFilePickerAsync(new()
                    {
                        Title = "导入 Video2X 6.4.0 命令行版",
                        FileTypeFilter = [new("ZIP 安装包") { Patterns = ["*.zip"] }]
                    });
                    if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) await Import(path);
                }
                else
                {
                    var folders = await StorageProvider.OpenFolderPickerAsync(new()
                        { Title = "选择包含 video2x.exe 的可信工具目录" });
                    if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path) await Select(path);
                }
            }
            catch (Exception ex) { Fail(LocalData.Reason(ex)); }
            finally { pickingVideoTool = false; }
        }
        void OpenDefault()
        {
            try { Open(Directory.CreateDirectory(processor.DefaultDirectory).FullName); }
            catch (Exception) { Fail("无法创建默认目录，请解压到其他可写目录，再点「选择已有目录」。"); }
        }
        void Refresh()
        {
            panel.Children.Clear();
            var installed = processor.Installed;
            string path;
            try { path = processor.DirectoryPath; }
            catch (Exception ex) { path = LocalData.Reason(ex); }
            var custom = !string.Equals(path, processor.DefaultDirectory, StringComparison.OrdinalIgnoreCase);
            var guide = !inSettings || !installed || deviceError != null;
            var actions = V(inSettings ? 6 : 10);
            actions.IsEnabled = !checkingDevice;
            var notice = setupProgress ?? setupError ?? deviceError;
            if (notice != null) panel.Children.Add(Wrap(notice, checkingDevice ? "SecondaryText" : "Error", 13));
            if (guide)
            {
                actions.Children.Add(Wrap("Video2X 6.4.0   ·   Windows x64 命令行版   ·   197 MB   ·   显卡需支持 Vulkan", "Text", 13));
                actions.Children.Add(H(8, B("下载组件", () => _ = Download(VideoPackage.Mirror), "queue", "primary"),
                    B("导入安装包", () => _ = Pick(true), "file", "outline"),
                    B("选择已有目录", () => _ = Pick(false), "folder", "outline")));
                actions.Children.Add(H(4, T("默认使用作者镜像，备用下载", 13, "SecondaryText"),
                    B("GitHub", () => _ = Download(VideoPackage.GitHub), "link", "muted"),
                    B("SourceForge", () => _ = Download(VideoPackage.SourceForge), "link", "muted")));
                actions.Children.Add(new Border
                {
                    Background = C("Surface"), BorderBrush = C("Border"), BorderThickness = new Thickness(1),
                    Padding = new Thickness(14, 12), CornerRadius = new CornerRadius(10),
                    Child = H(10, Icon("file", "Accent", 20),
                        T("将 ZIP 拖到这里，拾流会自动校验并解压", 14, "Text", true))
                });
                actions.Children.Add(Wrap("手动解压到 tools\\video2x 时，请将 video2x.exe 和 models 文件夹放在该目录下。", size: 13));
                if (custom) actions.Children.Add(Wrap("当前目录  " + path, size: 13));
                var manual = H(6, B("打开默认目录", OpenDefault, "folder", "muted"),
                    B("重新检测", () => _ = CheckEngine(), "retry", "outline"));
                if (custom) manual.Children.Add(B("使用默认目录", () => _ = Select(null), "", "muted"));
                actions.Children.Add(manual);
            }
            else
            {
                actions.Children.Add(Wrap(path, size: 13));
                actions.Children.Add(H(6,
                    B("更换目录", () => _ = Pick(false), "folder", "outline"),
                    B("检查设备", () => _ = CheckEngine(), "gauge", "outline"),
                    B("使用默认目录", () => _ = Select(null), "", "muted"),
                    B("打开目录", () => Open(path), "", "muted")));
            }
            panel.Children.Add(actions);
            if (notice == null && installed && engine != null && inSettings)
                panel.Children.Add(Wrap($"Video2X {engine.Version} · " + string.Join(" / ", engine.Devices.Select(d => d.Label)), size: 13));
        }
        void OnReturn(object? sender, EventArgs e)
        {
            if (pickingVideoTool || checkingDevice || closing || !inSettings && dismiss != null) return;
            if (processor.Installed && engine == null) _ = CheckEngine();
        }
        panel.AttachedToVisualTree += (_, _) => { SetupChanged += Refresh; Activated += OnReturn; };
        panel.DetachedFromVisualTree += (_, _) => { SetupChanged -= Refresh; Activated -= OnReturn; };
        DragDrop.SetAllowDrop(panel, true);
        panel.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = !checkingDevice && e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        panel.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            e.Handled = true;
            if (checkingDevice) return;
            var files = e.DataTransfer.TryGetFiles()?.ToArray();
            if (files is [var file] && file.TryGetLocalPath() is { } path &&
                Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase)) _ = Import(path);
            else Fail("请拖入一个 Video2X 命令行版 ZIP 安装包。");
        });
        Refresh();
        return panel;
    }
}
