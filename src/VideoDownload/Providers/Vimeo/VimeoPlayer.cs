using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;

namespace VideoDownload.Providers.Vimeo;

// 仅渲染官网播放器文档。登录仍走独立 Edge，媒体清单与分段交给无会话的 C# 传输器。
public sealed class VimeoPlayer(VimeoAccount account, ITransferBudget budget) : IVimeoPlayer
{
    private const string Host = "player.vimeo.com";

    public async Task<string> Read(string id, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Vimeo 播放器需要 Windows 和 WebView2。");
        if (!Regex.IsMatch(id, @"\A[1-9][0-9]{0,18}\z")) throw new InvalidDataException("Vimeo 视频编号无效。");
        using var slot = await budget.Acquire(Host, token, TransferPurpose.Metadata);
        var target = $"https://{Host}/video/{id}";
        return await account.Player(session => Dispatcher.UIThread.InvokeAsync(
            () => Document(target, session, token)), token);
    }

    private static bool Target(string raw, string target) =>
        Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.UserInfo == "" &&
        uri.GetLeftPart(UriPartial.Path) == target;

    private static bool Allowed(CoreWebView2WebResourceRequestedEventArgs args, string target)
    {
        if (!Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo != "" ||
            args.ResourceContext is CoreWebView2WebResourceContext.Media or CoreWebView2WebResourceContext.Websocket)
            return false;
        if (uri.IdnHost == "challenges.cloudflare.com" ||
            uri.IdnHost.EndsWith(".challenges.cloudflare.com", StringComparison.Ordinal)) return true;
        if (args.ResourceContext == CoreWebView2WebResourceContext.Document)
            return args.Request.Method == "GET" && Target(args.Request.Uri, target);
        return uri.IdnHost is Host or "f.vimeocdn.com";
    }

    private async Task<string> Document(string target, string? session, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        BrowserProfile? profile = null;
        CoreWebView2Controller? controller = null;
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            profile = new BrowserProfile();
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile.Folder);
            ct.ThrowIfCancellationRequested();
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            // HWND_MESSAGE 不创建可见窗口，浏览器只加载本次指定的播放器。
            controller = await environment.CreateCoreWebView2ControllerAsync(-3, options);
            var web = controller.CoreWebView2;
            _ = profile.ReleaseAfterExit((int)web.BrowserProcessId);
            profile = null;
            ct.ThrowIfCancellationRequested();
            web.IsMuted = true;
            web.Settings.IsGeneralAutofillEnabled = false;
            web.Settings.IsPasswordAutosaveEnabled = false;
            web.Settings.AreHostObjectsAllowed = false;
            web.Settings.IsWebMessageEnabled = false;
            web.Settings.AreDefaultScriptDialogsEnabled = false;
            web.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            web.DownloadStarting += (_, args) => args.Cancel = true;
            web.NewWindowRequested += (_, args) => args.Handled = true;
            web.NavigationStarting += (_, args) => args.Cancel = !Target(args.Uri, target);
            web.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            web.WebResourceRequested += (_, args) =>
            {
                if (!Allowed(args, target))
                    args.Response = environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
            };
            if (session != null)
            {
                var cookie = web.CookieManager.CreateCookie("vimeo", session, Host, "/");
                cookie.IsSecure = cookie.IsHttpOnly = true;
                web.CookieManager.AddOrUpdateCookie(cookie);
            }
            web.WebResourceResponseReceived += async (_, args) =>
            {
                try
                {
                    if (ready.Task.IsCompleted || !Target(args.Request.Uri, target) || args.Request.Method != "GET") return;
                    var response = args.Response;
                    if (response.StatusCode == 429)
                        throw new SitePauseRequired("Vimeo 限制了访问频率，请稍后重试。");
                    if (response.StatusCode is not (200 or 401 or 403))
                        throw new InvalidDataException($"Vimeo 播放器请求失败（{response.StatusCode}）。");
                    using var stream = await response.GetContentAsync();
                    using var body = new MemoryStream();
                    var buffer = new byte[32768];
                    while (await stream.ReadAsync(buffer, ct) is > 0 and var n)
                    {
                        if (body.Length + n > 2 << 20) throw new InvalidDataException("Vimeo 播放器响应过大。");
                        await budget.Wait(n, ct);
                        body.Write(buffer, 0, n);
                    }
                    var html = Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length);
                    // 官网可能先返回连接验证页，再自行导航回原视频。只等待官网完成，不提交验证。
                    if (html.Contains("security of your connection") || !html.Contains("window.playerConfig") &&
                        html.Contains("challenges.cloudflare.com")) return;
                    if (response.StatusCode == 401 && session == null)
                        throw new LoginRequired("请登录 Vimeo 后重新核对。", VimeoSite.SiteId);
                    if (response.StatusCode != 200)
                        throw new InvalidDataException("Vimeo 拒绝播放，请核对视频权限或嵌入限制。");
                    ready.TrySetResult(html);
                }
                catch (Exception e) { ready.TrySetException(e); }
            };
            web.Navigate(target);
            return await ready.Task.WaitAsync(TimeSpan.FromSeconds(45), ct);
        }
        catch (TimeoutException)
        {
            throw new SitePauseRequired("Vimeo 播放器未能完成连接验证，请在官网确认可播放后重试。", true);
        }
        catch (Exception e) when (e is not (OperationCanceledException or LoginRequired or InvalidDataException or SitePauseRequired))
        {
            throw new InvalidOperationException("无法加载 Vimeo 播放器，请检查网络及 Edge WebView2 运行时。");
        }
        finally
        {
            ready.TrySetCanceled();
            controller?.Close();
            profile?.Dispose();
        }
    }
}
