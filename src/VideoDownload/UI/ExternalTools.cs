using Avalonia.Controls;
using Avalonia.Platform.Storage;
using VideoDownload.Infrastructure.Extraction;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    private Control? updateIndicator;
    private bool updateAvailable;
    private void IndicateUpdate(bool available)
    {
        updateAvailable = available;
        if (updateIndicator != null) updateIndicator.IsVisible = available;
    }

    private async Task MonitorUpdates(IExtractionManagement tools, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await tools.Check(false, ct);
                IndicateUpdate(tools.HasUpdate);
            }
            catch (Exception) { /* 后台检查不打断下载，手动检查时显示错误。 */ }
            try { await Task.Delay(TimeSpan.FromDays(1), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async void ShowTools(IExtractionManagement tools, Func<CancellationToken,Task>? operation = null)
    {
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var ct = scope.Token;
        var path = Wrap("", size: 13);
        var versions = Wrap("", "Text", 14);
        var latest = Wrap("", size: 13);
        var notice = Wrap("", size: 13);
        ExtractionStatus? status = null;
        var install = B("安装更新", () =>
        {
            var next = status!.Update!;
            Confirm("安装更新", $"安装 yt-dlp {next.Resolver} 和 EJS {next.Scripts}？将以访客身份验证 YouTube 公开样本，通过后切换。",
                token => tools.Install(next, token));
        }, "", "soft");
        var notes = B("发行说明", async () =>
        {
            try { await Launcher.LaunchUriAsync(new Uri("https://github.com/yt-dlp/yt-dlp/releases")); }
            catch (Exception) { Error("无法打开浏览器。"); }
        }, "", "muted");
        var rollback = B("回滚", () => Confirm("回滚", $"切换到上一版本 {status?.Previous}？在途请求继续使用原版本。",
            tools.Rollback), "", "outline");
        var clean = B("清理旧版", () => Confirm("清理旧版",
            $"清理 {status?.Obsolete} 个旧版本？保留基线、当前、上一版和使用中的文件。",
            token => Task.Run(() => tools.Clean(), token)), "", "muted");
        var actions = V(8);
        var open = B("打开目录", () => Open(status!.Directory), "folder", "muted");
        var packages = B("打开活动包", () => Open(status!.PackageDirectory), "", "muted");
        var choose = B("选择目录", () => _ = Pick(), "folder", "outline");
        var reset = B("恢复自动查找", () => _ = Execute(token => tools.Select(null, token)), "", "muted");
        var check = B("检查更新", () => _ = Execute(token => tools.Check(true, token)), "", "outline");
        actions.Children.Add(H(6, choose, open, reset, packages));
        actions.Children.Add(latest);
        actions.Children.Add(H(6, check, install, notes, rollback, clean));
        var body = V(12, MediaToolSettings(), Line(T("媒体解析工具", 14, "Text", true), true),
            path, versions, actions, notice, OptimizationSettings(), B("返回设置", Preferences, "", "muted"));
        var dialog = Dialog("外部工具", body, cancel: "完成", width: 610);
        _ = Execute(operation);
        await dialog;
        scope.Cancel();

        async void Confirm(string title, string prompt, Func<CancellationToken,Task> command)
        {
            var agreed = await Tell(title, prompt, "确认" + title);
            if (!closing) ShowTools(tools, agreed ? command : null);
        }

        void Error(string text)
        {
            notice.Foreground = C("Error");
            notice.Text = text;
            notice.IsVisible = true;
        }

        async Task Pick()
        {
            try
            {
                var folders = await StorageProvider.OpenFolderPickerAsync(
                    new() { Title = "选择包含 python、node 和 packages 的解析工具目录" });
                if (folders.FirstOrDefault()?.TryGetLocalPath() is { } folder && !ct.IsCancellationRequested)
                    await Execute(token => tools.Select(folder, token));
            }
            catch (Exception) { Error("无法选择工具目录。"); }
        }

        async Task Execute(Func<CancellationToken,Task>? command)
        {
            actions.IsEnabled = false;
            var failed = false;
            notice.Foreground = C("SecondaryText");
            notice.Text = command == null ? "正在校验解析工具…" : "正在处理并复验工具，关闭可取消…";
            notice.IsVisible = true;
            try
            {
                if (command != null) await command(ct);
            }
            catch (Exception e) { failed = true; Error(Reason(e)); }
            try
            {
                status = await tools.Inspect(ct);
                var v = status.Versions;
                path.Text = (status.Custom ? "自定义   " : "自动   ") + status.Directory;
                versions.Text = $"yt-dlp {v.Resolver}     EJS {v.Scripts}     Python {v.Python}     Node.js {v.Node}";
                latest.Text = status.Update is { } update
                    ? (update.NewerThan(v) ? $"可更新至 yt-dlp {update.Resolver} · EJS {update.Scripts}" : "当前组合已是最新")
                        + $"    ·    上次检查 {update.Checked.LocalDateTime:MM-dd HH:mm}"
                    : "每天自动检查一次，仅手动安装。";
                if (status.Previous != null) latest.Text += $"\n上一版本 {status.Previous}    ·    可清理 {status.Obsolete} 个旧版本";
                notice.IsVisible = failed;
            }
            catch (Exception e)
            {
                status = null;
                path.Text = versions.Text = latest.Text = "";
                Error(Reason(e));
            }
            open.IsEnabled = status != null;
            packages.IsVisible = status != null;
            install.IsVisible = status?.Update?.NewerThan(status.Versions) == true;
            if (status != null && !ct.IsCancellationRequested) IndicateUpdate(install.IsVisible);
            rollback.IsVisible = status == null || status.Previous != null;
            clean.IsVisible = status?.Obsolete > 0;
            actions.IsEnabled = true;
        }

        static string Reason(Exception e) => e switch
        {
            ExtractionException => e.Message,
            HttpRequestException or OperationCanceledException => "无法连接发行源，请稍后重试。",
            IOException or UnauthorizedAccessException => "工具目录不可用或正在使用，请检查路径和写入权限。",
            _ => "工具验证未通过，请检查版本和目录后重试。"
        };
    }
}
