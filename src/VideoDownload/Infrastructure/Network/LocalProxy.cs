namespace VideoDownload.Infrastructure.Network;

// 仅由明确启用的专属路径调用。禁止从输入、上游响应或命令行指定代理地址。
internal static class LocalProxy
{
    internal static Uri? For(Uri page)
    {
        var policy = HttpClient.DefaultProxy;
        if (policy.IsBypassed(page)) return null;
        var proxy = policy.GetProxy(page);
        return proxy is { Scheme: "http", Host: "127.0.0.1" or "localhost", Port: > 0,
            UserInfo.Length: 0, AbsolutePath: "/", Query.Length: 0, Fragment.Length: 0 }
            ? new Uri($"http://127.0.0.1:{proxy.Port}") : null;
    }
}
