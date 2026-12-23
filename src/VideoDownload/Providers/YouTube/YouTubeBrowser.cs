using System.Net;

namespace VideoDownload.Providers.YouTube;

/// <summary>仅为本次用户发起的登录创建全新临时浏览环境。没有接收现有浏览器路径或用户配置的入口。</summary>
internal sealed class YouTubeBrowser(LocalData data)
{
    internal static readonly Uri Home = new("https://www.youtube.com/");
    internal static bool Allowed(string name) => name is "SID" or "HSID" or "SSID" or "APISID" or "SAPISID"
        or "SIDCC" or "LOGIN_INFO" or "__Secure-1PSID" or "__Secure-3PSID"
        or "__Secure-1PAPISID" or "__Secure-3PAPISID" or "__Secure-1PSIDTS" or "__Secure-3PSIDTS"
        or "__Secure-1PSIDCC" or "__Secure-3PSIDCC";

    private readonly IsolatedEdge edge = new(data, "youtube-login", Home, Home,
        (domain, name) => (domain is ".youtube.com" or "www.youtube.com" or ".www.youtube.com") && Allowed(name));

    internal void Recover() => edge.Recover();
    internal Task<CookieContainer> Open(CancellationToken ct) => edge.Open(ct);
}
