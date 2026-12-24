using System.Net;
using Avalonia;
using Avalonia.Controls;
using Microsoft.Web.WebView2.Core;
using VideoDownload.Infrastructure.Storage;

namespace VideoDownload;

/// <summary>隔离的临时网页，仅为一次授权服务。业务客户端不依赖 WebView2。</summary>
internal sealed class LoginBrowser(WebLoginPage page, Action<string> showHost) : Control, ILoginBrowser
{
    private CoreWebView2Controller? controller;
    private readonly SemaphoreSlim check = new(0, 1);
    private bool closed;

    public void Navigate(Uri target)
    {
        if (!closed && page.Allows(target))
            controller?.CoreWebView2.Navigate(target.AbsoluteUri);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this)?.TryGetPlatformHandle() is { HandleDescriptor: "HWND" } parent)
            _ = Initialize(parent.Handle);
        else
            page.Fail("当前窗口不支持内嵌网页。");
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CloseBrowser();
        base.OnDetachedFromVisualTree(e);
    }

    public void CloseBrowser()
    {
        closed = true;
        LayoutUpdated -= ResizeBrowser;
        controller?.Close();
        controller = null;
    }

    private async Task Initialize(nint handle)
    {
        BrowserProfile? profile = null;
        try
        {
            profile = new BrowserProfile();
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile.Folder);
            if (closed)
                return;
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            var current = await environment.CreateCoreWebView2ControllerAsync(handle, options);
            _ = profile.ReleaseAfterExit((int)current.CoreWebView2.BrowserProcessId);
            profile = null;
            if (closed)
            {
                current.Close();
                return;
            }
            controller = current;
            var web = current.CoreWebView2;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.IsPasswordAutosaveEnabled = false;
            web.Settings.IsGeneralAutofillEnabled = false;
            web.Settings.AreHostObjectsAllowed = false;
            web.Settings.IsWebMessageEnabled = false;
            web.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            web.DownloadStarting += (_, args) => args.Cancel = true;
            web.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var target) && page.Allows(target))
                    web.Navigate(target.AbsoluteUri);
            };
            web.NavigationStarting += (_, args) =>
            {
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var target) || !page.Allows(target))
                    args.Cancel = true;
                else
                    showHost(target.IdnHost);
            };
            // 第三方组件可能仍在加载，主文档可用后即可核对用户操作产生的会话。
            web.ContentLoading += (_, args) =>
            {
                if (!closed && !args.IsErrorPage)
                    page.Attach(this);
            };
            web.NavigationCompleted += (_, args) =>
            {
                if (closed)
                    return;
                if (args.IsSuccess)
                    page.Attach(this);
                else if (args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                {
                    showHost("页面加载失败，请检查网络或重试");
                    page.Fail("登录页面加载失败，请检查网络后重试。");
                }
                Check();
            };
            LayoutUpdated += ResizeBrowser;
            ResizeBrowser(null, EventArgs.Empty);
            current.IsVisible = true;
            Navigate(page.Start);
        }
        catch (Exception)
        {
            if (!closed)
                page.Fail("网页启动失败，请检查 Microsoft Edge WebView2 运行时是否可用。");
        }
        finally { profile?.Dispose(); }
    }

    private void ResizeBrowser(object? sender, EventArgs e)
    {
        if (controller == null)
            return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null || this.TranslatePoint(default, top) is not { } offset)
            return;
        var scale = top.RenderScaling;
        var rect = new System.Drawing.Rectangle((int)(offset.X * scale), (int)(offset.Y * scale),
            (int)(Bounds.Width * scale), (int)(Bounds.Height * scale));
        if (controller.Bounds != rect)
        {
            controller.Bounds = rect;
            controller.ZoomFactor = Math.Clamp(Math.Min(Bounds.Height / 650, Bounds.Width / 1024), .65, 1);
        }
    }

    public void Check()
    {
        if (check.CurrentCount == 0)
            check.Release();
    }

    public async Task WaitForCheck(CancellationToken token) =>
        await check.WaitAsync(TimeSpan.FromSeconds(4), token);

    public async Task<CookieContainer> Session(Uri[] addresses, CancellationToken token)
    {
        var jar = new CookieContainer(512, 128, 8192);
        foreach (var address in addresses)
        {
            token.ThrowIfCancellationRequested();
            if (closed || controller == null)
                throw new OperationCanceledException(token);
            if (!page.Allows(address))
                throw new InvalidOperationException("该地址不属于本次登录。");
            var cookies = await controller.CoreWebView2.CookieManager.GetCookiesAsync(address.AbsoluteUri);
            foreach (var item in cookies)
            {
                try
                {
                    var cookie = item.ToSystemNetCookie();
                    if (item.IsSession)
                        cookie.Expires = DateTime.MinValue;
                    if (!cookie.Expired)
                        jar.Add(cookie);
                }
                catch (CookieException) { /* 浏览器允许部分 HTTP 客户端无法表示的 Cookie。 */ }
            }
        }
        return jar;
    }
}
