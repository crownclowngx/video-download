using System.Net;

namespace VideoDownload.Providers.YouTube;

/// <summary>仅在用户主动登录时打开拾流专用环境，不连接日常浏览器。</summary>
internal sealed class YouTubeBrowser(LocalData data)
{
    internal static readonly Uri Home = new("https://www.youtube.com/");
    internal static bool Allowed(string name) => name is "SID" or "HSID" or "SSID" or "APISID" or "SAPISID"
        or "SIDCC" or "LOGIN_INFO" or "__Secure-1PSID" or "__Secure-3PSID"
        or "__Secure-1PAPISID" or "__Secure-3PAPISID" or "__Secure-1PSIDTS" or "__Secure-3PSIDTS"
        or "__Secure-1PSIDCC" or "__Secure-3PSIDCC";

    private readonly IsolatedEdge edge = new(data, "youtube-login", Home, Home,
        (domain, name) => (domain is ".youtube.com" or "www.youtube.com" or ".www.youtube.com") && Allowed(name),
        retain: true);

    internal bool HasProfile => edge.HasProfile;
    internal void Forget() => edge.Forget();
    internal void Recover() => edge.Recover();
    internal Task<CookieContainer> Open(CancellationToken ct) => edge.Open(ct);
}
