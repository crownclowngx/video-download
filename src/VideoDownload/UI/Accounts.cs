using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    /// <summary>
    /// 账号行取自已注册的站点能力。没有登录策略的站点只显示可用状态。
    /// </summary>
    private void Preferences()
    {
        var data = V(
            14,
            T("下载", 16, "Text", true),
            Col(
                "*,Auto",
                T("同时下载的任务数"),
                Choose(
                    ["1", "2", "3", "4", "5"],
                    settings.Parallel.ToString(),
                    v =>
                    {
                        settings.Parallel = int.Parse(v);
                        queue.Save();
                    }
                )
            ),
            Col(
                "*,Auto",
                T("下载限速"),
                Choose(
                    ["不限速", "1 MB/s", "2 MB/s", "5 MB/s", "10 MB/s", "20 MB/s"],
                    settings.Limit == 0 ? "不限速" : settings.Limit + " MB/s",
                    v =>
                    {
                        settings.Limit = v == "不限速" ? 0 : int.Parse(v.Split(' ')[0]);
                        queue.Save();
                        Footer.Content = Bottom();
                    }
                )
            ),
            B(
                "更改默认保存位置",
                () =>
                {
                    dismiss?.Invoke();
                    _ = Folder(true);
                },
                "folder",
                "outline"
            ),
            MediaToolSettings(),
            Line(Pad(T("全部站点与账号", 16, "Text", true), 0, 12), true)
        );
        foreach (var pair in sites.All)
        {
            var site = pair.Key;
            var auth = sites.Accounts.GetValueOrDefault(site);
            var row = H(6);
            var identity = auth == null ? "无需登录" : auth.Account ?? "未登录";
            if (auth != null)
            {
                if (auth.Account != null)
                    row.Children.Add(
                        B(
                            "退出",
                            async () =>
                            {
                                if (
                                    await Tell(
                                        "退出登录？",
                                        "清除本机登录状态，依赖此账号的文件可能需要重新登录。已完成文件与历史记录会保留。",
                                        "退出"
                                    )
                                )
                                {
                                    try
                                    {
                                        auth.Logout();
                                        if (selection != null)
                                            await Run("正在刷新…", async ct =>
                                            {
                                                await RefreshAttachments(selection, site, ct);
                                                await Probe(selection, ct);
                                            });
                                    }
                                    catch (Exception e)
                                    {
                                        await Tell("退出失败", LocalData.Reason(e));
                                    }
                                }
                                Preferences();
                            },
                            "",
                            "muted"
                        )
                    );
                row.Children.Add(
                    B(
                        auth.Account == null ? "登录" : "重新登录",
                        () => _ = Login(site, true),
                        "",
                        "soft"
                    )
                );
            }
            data.Children.Add(
                Col("*,Auto", V(3, T(pair.Value.Name), T(identity, 13, "SecondaryText")), row)
            );
        }
        _ = Dialog("设置", data, null, "完成", 564);
    }

    private Control MediaToolSettings()
    {
        var path = Wrap("", size: 13);
        var warning = Wrap("", "Error", 13);
        var open = B("打开目录", () => Open(mediaTools.CurrentDirectory), "folder", "muted");
        var reset = B("恢复自动查找", () => Save(null), "", "muted");
        var choose = B("选择目录", async () =>
        {
            try
            {
                var folders = await StorageProvider.OpenFolderPickerAsync(
                    new() { Title = "选择包含 ffmpeg 和 ffprobe 的目录" }
                );
                if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } folder)
                    return;
                if (!MediaTools.HasPair(folder))
                {
                    Error("请选中同时包含 ffmpeg 和 ffprobe 的目录，原设置已保留。");
                    return;
                }
                Save(folder);
            }
            catch (Exception e)
            {
                Error(LocalData.Reason(e));
            }
        }, "folder", "outline");

        void Error(string text)
        {
            warning.Text = text;
            warning.Foreground = C("Error");
            warning.IsVisible = true;
        }

        void Refresh()
        {
            var directory = mediaTools.CurrentDirectory;
            var custom = settings.MediaToolDirectory != null;
            path.Text = directory == "" ? "系统 PATH" : (custom ? "自定义   " : "自动   ") + directory;
            open.IsEnabled = Directory.Exists(directory);
            warning.IsVisible = directory != "" && !MediaTools.HasPair(directory);
            warning.Text = custom ? "目录中缺少 ffmpeg 或 ffprobe。" : "首次下载音视频时自动安装。";
            warning.Foreground = C(custom ? "Error" : "SecondaryText");
        }

        void Save(string? directory)
        {
            settings.MediaToolDirectory = directory;
            queue.Save();
            Refresh();
            if (queue.StorageError != null)
                Error(queue.StorageError);
        }

        Refresh();
        return V(6, T("FFmpeg 工具目录", 14, "Text", true), path, warning, H(6, choose, open, reset));
    }

    // 首版每站点维护一个活动身份。相同站点并发请求共享本次验证，避免重复生成二维码。
    private readonly Dictionary<string, Task<bool>> sessions = [];

    /// <summary>
    /// 登录协调入口。登录成功只触发重新检查，保留原选择会话，禁止自动提交。
    /// </summary>
    private async Task<bool> Login(string site, bool settingsOrigin = false)
    {
        if (sessions.TryGetValue(site, out var current))
            return await current;
        if (!sites.Accounts.TryGetValue(site, out var auth))
            return false;
        var task = Authorize(auth);
        sessions[site] = task;
        bool success;
        try
        {
            success = await task;
        }
        finally
        {
            sessions.Remove(site);
        }
        if (success)
        {
            queue.Authenticated(site);
            if (selection is { } s)
            {
                await Run(
                    "正在刷新可用选项…",
                    async ct =>
                    {
                        await RefreshAttachments(s, site, ct);
                        await Probe(s, ct);
                    }
                );
            }
        }
        if (settingsOrigin && !closing)
            Preferences();
        return success;
    }

    /// <summary>
    /// 身份变化后刷新已经加载的可选附件，尚未展开的分支在首次访问时自然使用新身份。
    /// </summary>
    private static async Task RefreshAttachments(Selection s, string site, CancellationToken ct)
    {
        var affected = s.Nodes.Where(n => n.OptionalTypes.Length > 0
            && (n.LoaderSite ?? n.File?.Site ?? s.Catalog.Site) == site).ToArray();
        // 在首次请求之前标记全部受影响项。取消、失败或暂时关闭类型时不能复用旧身份的结果。
        foreach (var node in affected)
            node.InvalidateFiles();
        var flags = s.Effective();
        foreach (var node in affected)
            if (flags[node.Id] && s.NeedsLoad(node))
                await node.RefreshFiles(ct);
    }

    /// <summary>
    /// 视图仅展示策略提供的步骤和临时图像，不持有凭据。
    /// 关闭弹层时取消当前等待，重试创建独立会话。旧轮次的进度不能写入新弹层。
    /// </summary>
    private async Task<bool> Authorize(IAuthProvider auth)
    {
        while (!closing)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var image = new Image { Width = 204, Height = 204 };
            var messageBlock = Wrap("正在获取登录信息…");
            messageBlock.HorizontalAlignment = HorizontalAlignment.Center;
            var display = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = Brushes.White,
                CornerRadius = new CornerRadius(10),
                Child = image,
                Padding = new Thickness(5),
                IsVisible = false,
            };
            var text = sites.All[auth.Site].Name + " · " + auth.Method;
            var screen = Dialog(text, V(15, display, messageBlock), null, "稍后再说", 460);
            var end = dismiss;
            var updates = new Progress<LoginStep>(step =>
            {
                if (screen.IsCompleted || cts.IsCancellationRequested)
                    return;
                messageBlock.Text = step.Message;
                if (step.Qr != null)
                {
                    image.Source = new Avalonia.Media.Imaging.Bitmap(new MemoryStream(step.Qr));
                    display.IsVisible = true;
                }
            });
            try
            {
                var login = auth.Login(updates, cts.Token);
                if (await Task.WhenAny(screen, login) == screen)
                    cts.Cancel();
                await login;
                if (dismiss == end)
                    end?.Invoke();
                return !cts.IsCancellationRequested;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception e)
            {
                if (screen.IsCompleted || !await Tell(text, LocalData.Reason(e), "重试"))
                    return false;
            }
        }
        return false;
    }
}
