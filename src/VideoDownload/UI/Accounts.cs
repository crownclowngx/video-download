using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VideoDownload.Infrastructure.Media;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    private async Task ManageTemporary()
    {
        var items = temporary.PendingCleanup;
        var summary = await temporary.Cleanup(items, delete: false);
        var text = items.Length == 0 ? "暂无待清理的暂存文件。"
            : $"待清理 {items.Length} 项，共 {Bytes(summary.Bytes)}。\n\n"
                + string.Join("\n", items.Select(item => Path.GetFileName(item.Target)).Concat(summary.Errors));
        text += "\n\n下载中、已暂停和可恢复的文件会继续保留。";
        if (await Tell("管理暂存文件", text, items.Length > 0 ? "确认清理" : null))
        {
            var result = await temporary.Cleanup(items, delete: true);
            await Tell("清理结果", $"已释放 {Bytes(result.Bytes)}。\n" + string.Join("\n", result.Errors));
        }
    }

    private void ApplyBudget() => bandwidth.Configure(settings);

    /// <summary>按已注册的站点能力显示账号与登录操作。</summary>
    private void Preferences()
    {
        Control Limit(string label, string hint, int current, int max, Action<int> set, string unit, bool schedule = false)
        {
            var values = Enumerable.Range(1, max).Select(v => v + unit).ToArray();
            var choice = ChooseIndex(values, Math.Clamp(current, 1, max) - 1, i =>
            {
                set(i + 1);
                ApplyBudget();
                if (workspaceRef.SavePreferences() && schedule)
                    Dispatcher.UIThread.Post(queue.Pump);
            });
            Avalonia.Automation.AutomationProperties.SetName(choice, label);
            return Col("*,Auto", V(2, T(label), Wrap(hint, "SecondaryText", 12)), choice);
        }

        var siteLimits = V(12);
        foreach (var provider in sites.All.Values.Where(s => s.DefaultDownloadLimit != null))
            siteLimits.Children.Add(Limit(provider.Name + " 并发文件上限", "所有任务共享该站点的文件并发上限",
                settings.DownloadLimit(provider), 4, n => settings.SiteDownloadLimits[provider.Id] = n, " 个文件", true));
        siteLimits.IsVisible = siteLimits.Children.Count > 0;
        siteLimits.Children.Insert(0, T("站点下载限制", 16, "Text", true));

        var connections = V(12,
            Check("减少界面动效（本次运行）", reduceMotion, value =>
            {
                reduceMotion = value;
                Draw();
            }),
            Limit("全局最大下载连接数", "所有任务和分块共享，调低后已有连接会自然结束",
                settings.MaxDownloadConnections, AppPreferences.ConnectionCeiling, n => settings.MaxDownloadConnections = n, " 个连接"),
            Limit("同一主机最大下载连接数", "同一主机共享，实际连接数还受全局上限约束",
                settings.MaxConnectionsPerHost, AppPreferences.HostConnectionCeiling, n => settings.MaxConnectionsPerHost = n, " 个连接"));
        connections.IsVisible = false;
        var advanced = B("高级设置", () => connections.IsVisible = !connections.IsVisible, "chev", "muted");
        advanced.HorizontalAlignment = HorizontalAlignment.Left;
        advanced.Click += (_, _) => advanced.Content = H(8,
            Icon(connections.IsVisible ? "down" : "chev", "SecondaryText"), T("高级设置", 14, "SecondaryText"));

        var data = V(
            12,
            T("下载设置", 16, "Text", true),
            Limit("同时下载任务数", "队列中允许同时运行的任务数量", settings.Parallel, 5, n => settings.Parallel = n, " 个任务", true),
            Limit("每个任务并发文件数", "单个任务内同时下载的文件数量，仅对支持的来源生效",
                settings.FilesPerJob, 4, n => settings.FilesPerJob = n, " 个文件", true),
            Limit("单文件并发分块数", "单个文件同时传输的数据块数量，仅对支持分块的来源生效",
                settings.RangesPerFile, 4, n => settings.RangesPerFile = n, " 个分块"),
            Limit("资源并发核对数", "下载前同时检查的资源数量",
                settings.InspectionParallel, 6, n => settings.InspectionParallel = n, " 个资源"),
            Check("跳过已下载的同规格视频（含其他目录）", settings.SkipDownloaded, value =>
            {
                settings.SkipDownloaded = value;
                workspaceRef.SavePreferences();
            }),
            siteLimits,
            Col(
                "*,Auto",
                T("下载限速", 16, "Text", true),
                Choose(
                    ["不限速", "1 MB/s", "2 MB/s", "5 MB/s", "10 MB/s", "20 MB/s"],
                    settings.Limit == 0 ? "不限速" : settings.Limit + " MB/s",
                    v =>
                    {
                        settings.Limit = v == "不限速" ? 0 : int.Parse(v.Split(' ')[0]);
                        ApplyBudget();
                        workspaceRef.SavePreferences();
                        Footer.Content = Bottom();
                    }
                )
            ),
            advanced,
            connections,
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
            extraction == null ? MediaToolSettings() :
                B(updateAvailable ? "外部工具 · 有可用更新" : "外部工具", () => ShowTools(extraction), "settings", "outline"),
            B("管理暂存文件", () => _ = ManageTemporary(), "folder", "outline"),
            Line(Pad(T("全部站点与账号", 16, "Text", true), 0, 12), true)
        );
        data.Margin = new Thickness(0, 0, 12, 0);
        var providers = sites.All.Values.Where(s => s is not Infrastructure.ILibraryCatalog);
        foreach (var site in providers.Select(s => s.Id).Union(sites.Accounts.Keys))
        {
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
                                        await IdentityChanged(site);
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
                Col("*,Auto", V(3, T(auth?.Name ?? sites.All[site].Name), T(identity, 13, "SecondaryText")), row)
            );
        }
        _ = Dialog("设置", data, null, "完成", 564);
    }

    private Control MediaToolSettings()
    {
        var path = Wrap("", size: 13);
        var version = T("", 13, "SecondaryText");
        async Task ReadVersion(string directory)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                var (ffmpeg, ffprobe) = await mediaTools.Versions(directory, timeout.Token);
                var text = $"FFmpeg {ffmpeg}     FFprobe {ffprobe}";
                if (directory == mediaTools.CurrentDirectory) version.Text = text;
            }
            catch (Exception)
            {
                if (directory == mediaTools.CurrentDirectory) version.Text = "无法读取版本，请检查工具目录。";
            }
        }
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
            version.IsVisible = !warning.IsVisible;
            version.Text = "正在读取版本…";
            if (version.IsVisible) _ = ReadVersion(directory);
        }

        void Save(string? directory)
        {
            settings.MediaToolDirectory = directory;
            workspaceRef.SavePreferences();
            Refresh();
            if (queue.StorageError != null)
                Error(queue.StorageError);
        }

        Refresh();
        return V(6, T("FFmpeg 工具目录", 14, "Text", true), path, version, warning, H(6, choose, open, reset));
    }

    // 首版每站点维护一个活动身份。相同站点并发请求共享本次验证，避免重复发起授权。
    private readonly Dictionary<string, Task<bool>> sessions = [];

    /// <summary>
    /// 登录协调入口。登录成功只触发重新检查，保留原选择会话，禁止自动提交。
    /// </summary>
    private async Task<bool> Login(string site, bool settingsOrigin = false, string? focusId = null)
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
            await IdentityChanged(site, focusId);
        }
        if (settingsOrigin && !closing)
            Preferences();
        return success;
    }

    // 待选批次可跨页面保留。先同步失效，只有当前会话需要立即重新查询。
    private Task IdentityChanged(string site, string? focusId = null)
    {
        foreach (var item in pending)
            item.Catalog.InvalidateIdentity(site);
        samples.Clear();
        checkedOptions.Clear();
        needsLogin = null;
        if (selection is not { } s)
            return Task.CompletedTask;
        return Run("正在刷新可用选项…", async ct =>
        {
            try
            {
                await s.RefreshIdentity(site, ct, focusId);
                await Probe(s, ct);
            }
            catch (LoginRequired e)
            {
                needsLogin = e.Site ?? site;
                throw;
            }
        });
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
            var text = auth.Name + " · " + auth.Method;
            var screen = Dialog(text, V(15, display, messageBlock), null, "稍后再说", 460);
            var end = dismiss;
            LoginBrowser? web = null;
            Avalonia.Media.Imaging.Bitmap? bitmap = null;
            var updates = new Progress<LoginStep>(step =>
            {
                if (screen.IsCompleted || cts.IsCancellationRequested)
                    return;
                messageBlock.Text = step.Message;
                if (step.Web is { } page && web == null)
                {
                    if (!OperatingSystem.IsWindows())
                    {
                        page.Fail("此网页登录目前需要 Windows 和 Microsoft Edge WebView2 运行时。");
                        return;
                    }
                    var origin = T(page.Start.IdnHost, 13, "SecondaryText");
                    web = new LoginBrowser(page, domain => origin.Text = domain);
                    var cancel = B("稍后再说", () => end?.Invoke(), "", "outline");
                    var check = B("我已登录，重新检查", web.Check, "", "primary");
                    var links = H(12, origin);
                    if (page.Alternate is { } alternate)
                        links.Children.Add(B("从官网首页登录", () => web.Navigate(alternate), "", "soft"));
                    var header = Col("*,Auto", T(text, 18, "Text", true), links);
                    messageBlock = Wrap(step.Message);
                    var footer = Col("*,Auto", messageBlock, H(10, cancel, check));
                    var loading = T("正在打开官方网站…", 14, "SecondaryText");
                    loading.HorizontalAlignment = HorizontalAlignment.Center;
                    var layout = Rows("Auto,*,Auto", header, new Panel { Children = { loading, web } }, footer);
                    layout.RowSpacing = 12;
                    var frame = new Border
                    {
                        Background = C("Surface"),
                        CornerRadius = new CornerRadius(14),
                        Padding = new Thickness(20, 16),
                        Child = layout,
                    };
                    void Fit(object? sender, SizeChangedEventArgs? args)
                    {
                        frame.Width = Math.Min(1060, ClientSize.Width - 60);
                        frame.Height = Math.Min(810, ClientSize.Height - 60);
                    }
                    Fit(null, null);
                    SizeChanged += Fit;
                    frame.DetachedFromVisualTree += (_, _) => SizeChanged -= Fit;
                    Modal.Content = frame;
                    cancel.Focus();
                }
                image.Source = null;
                bitmap?.Dispose();
                bitmap = null;
                display.IsVisible = step.Image != null;
                if (step.Image is { } bytes)
                {
                    using var stream = new MemoryStream(bytes);
                    image.Source = bitmap = new Avalonia.Media.Imaging.Bitmap(stream);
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
            finally
            {
                web?.CloseBrowser();
                image.Source = null;
                bitmap?.Dispose();
            }
        }
        return false;
    }
}
