namespace VideoDownload.Core;

/// <summary>一次授权尝试。策略等待宿主就绪，视图只根据请求挂载网页，不解析身份。</summary>
public sealed class WebLoginPage(Uri start, string[] navigationHosts, Uri? alternate = null)
{
    public Uri Start { get; } = start;
    public Uri? Alternate { get; } = alternate;
    public bool Allows(Uri target) => target.Scheme == Uri.UriSchemeHttps && target.IsDefaultPort
        && target.UserInfo.Length == 0 && navigationHosts.Contains(target.IdnHost, StringComparer.OrdinalIgnoreCase);

    private readonly TaskCompletionSource<ILoginBrowser> ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<ILoginBrowser> Opened(CancellationToken token) => ready.Task.WaitAsync(token);
    public void Attach(ILoginBrowser browser) => ready.TrySetResult(browser);
    public void Fail(string reason) => ready.TrySetException(new InvalidOperationException(reason));
}

/// <summary>只在当前登录期间有效。宿主按指定地址独立筛选会话，策略再通过本站 HTTP 验证。</summary>
public interface ILoginBrowser
{
    Task<System.Net.CookieContainer> Session(Uri[] addresses, CancellationToken token);
    Task WaitForCheck(CancellationToken token);
}
