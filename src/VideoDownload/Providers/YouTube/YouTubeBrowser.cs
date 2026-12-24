using System.Net;
using Microsoft.Playwright;
using VideoDownload.Infrastructure.Extraction;

namespace VideoDownload.Providers.YouTube;

public enum YouTubeRecoveryMode { Disabled, Offline, Online, Scheduled }

// 站点内部交接协议。测试可提供完全离线的专用环境，生产实现不接受外部目录或网址。
public interface IYouTubeBrowser
{
    Guid? Profile { get; }
    void Forget();
    void Recover();
    Task<CookieContainer> Open(CancellationToken ct);
    Task<(CookieContainer Cookies, string? Identity)> Reopen(Guid profile, YouTubeRecoveryMode mode, CancellationToken ct);
}

internal sealed class YouTubeBrowser(LocalData data) : IYouTubeBrowser
{
    internal static readonly Uri Home = new("https://www.youtube.com/");
    internal static bool Allowed(string name) => name is "SID" or "HSID" or "SSID" or "APISID" or "SAPISID"
        or "SIDCC" or "LOGIN_INFO" or "__Secure-1PSID" or "__Secure-3PSID"
        or "__Secure-1PAPISID" or "__Secure-3PAPISID" or "__Secure-1PSIDTS" or "__Secure-3PSIDTS"
        or "__Secure-1PSIDCC" or "__Secure-3PSIDCC";

    private readonly IsolatedEdge edge = new(data, "youtube-login", Home, Home,
        (domain, name) => (domain is ".youtube.com" or "www.youtube.com" or ".www.youtube.com") && Allowed(name),
        retain: true);

    public Guid? Profile => edge.RetainedProfile;
    public void Forget() => edge.Forget();
    public void Recover() => edge.Recover();
    public Task<CookieContainer> Open(CancellationToken ct) => edge.Open(ct);

    public async Task<(CookieContainer Cookies, string? Identity)> Reopen(Guid profile,
        YouTubeRecoveryMode mode, CancellationToken ct)
    {
        if (mode == YouTubeRecoveryMode.Offline)
            return (await edge.Reopen(profile, null, ct), null);
        if (mode is not (YouTubeRecoveryMode.Online or YouTubeRecoveryMode.Scheduled))
            throw new InvalidOperationException("没有授权自动恢复。");
        string? identity = null;
        var cookies = await edge.Reopen(profile, async (context, token) =>
        {
            identity = await VisitHome(context, token);
        }, ct);
        return (cookies, identity);
    }

    // 从离线启动，只允许固定首页作为文档。登录、跳转、账号选择和验证不交给自动化。
    private static async Task<string> VisitHome(IBrowserContext context, CancellationToken ct)
    {
        var page = await context.NewPageAsync();
        await context.RouteAsync("**/*", route =>
        {
            var request = route.Request;
            var allowed = request.IsNavigationRequest
                ? request.Url == Home.AbsoluteUri && request.Method == "GET" && request.RedirectedFrom == null
                : Uri.TryCreate(request.Url, UriKind.Absolute, out var uri)
                    && uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo == ""
                    && uri.IdnHost is "www.youtube.com" or "www.gstatic.com" or "i.ytimg.com"
                    && request.ResourceType is "script" or "stylesheet" or "xhr" or "fetch";
            return allowed ? route.ContinueAsync() : route.AbortAsync();
        });
        ct.ThrowIfCancellationRequested();
        await context.SetOfflineAsync(false);
        var response = await page.GotoAsync(Home.AbsoluteUri,
            new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 15000 }).WaitAsync(ct);
        if (response?.Status == 429) throw new ExtractionException(ExtractionError.RateLimited);
        if (response == null || response.Status >= 500) throw new HttpRequestException();
        if (!response.Ok || page.Url != Home.AbsoluteUri || response.Request.RedirectedFrom != null)
            throw new ExtractionException(ExtractionError.Unverified);
        var html = await response.TextAsync().WaitAsync(ct);
        if (!YouTubeLogin.IsLoggedIn(html)) throw new ExtractionException(ExtractionError.Unverified);
        await context.SetOfflineAsync(true);
        return YouTubeIdentity.Read(html) ?? throw new ExtractionException(ExtractionError.Unverified);
    }
}
