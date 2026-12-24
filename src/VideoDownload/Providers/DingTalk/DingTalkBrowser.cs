using Microsoft.Playwright;
using VideoDownload.Infrastructure.Network;

namespace VideoDownload.Providers.DingTalk;

// 仅在用户主动扫码时启动有界面的专用 Edge。只读取官网自行返回的目标元数据，不点击下载或验证按钮。
internal sealed class DingTalkBrowser(DingKind kind, LocalData data, ITransferBudget budget) : IDingBrowser
{
    private Uri Home => new(kind switch
    {
        DingKind.Live => "https://lv.dingtalk.com/",
        DingKind.Drive => "https://alidocs.dingtalk.com/",
        DingKind.Minutes => "https://shanji.dingtalk.com/",
        _ => "https://meeting.dingtalk.com/"
    });

    private Uri Page(DingLink? link) => link switch
    {
        { Kind: DingKind.Live } => new($"https://h5.dingtalk.com/group-live-share/index.htm?type=2#/room/{link.Parent}/live/{link.Id}"),
        { Kind: DingKind.Meeting } => new(Home, "record?conferenceId=" + link.Id),
        { Kind: DingKind.Drive } => new(Home, $"uni-preview?spaceId={link.Parent}&fileId={link.Id}"
            + (link.Target == "" ? "" : "&version=" + link.Target)),
        not null => new(link.Source),
        null when kind == DingKind.Live => new("https://h5.dingtalk.com/group-live-share/index.htm?type=2#/"),
        _ => Home
    };

    private IsolatedEdge Browser(Guid id, DingLink? target) =>
        new(data, "ding-" + kind + "-" + id.ToString("N"), Page(target), Home,
            (domain, name) => (domain.TrimStart('.') == Home.IdnHost || domain == ".dingtalk.com")
                && name is "LV_PC_SESSION" or "SESSION" or "JSESSIONID" or "DINGTALK_SESSION",
            retain: true);

    public async Task<Guid> Open(DingLink? target, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        try
        {
            var edge = Browser(id, target);
            await edge.Open(ct);
            if (edge.RetainedProfile == null)
                throw new InvalidOperationException("没有找到可复验的钉钉会话，请完成扫码并返回官网后关闭窗口。");
            return id;
        }
        catch { Forget(id); throw; }
    }

    public void Forget(Guid profile)
    {
        var edge = Browser(profile, null);
        try { edge.Forget(); edge.Recover(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public async Task<bool> Verify(Guid profile, DingLink? target, CancellationToken ct)
    {
        try { await Visit(profile, target, true, ct); return true; }
        catch (LoginRequired) { return false; }
    }

    public async Task<DingPage> Read(Guid profile, DingLink link, CancellationToken ct) =>
        await Visit(profile, link, false, ct) ?? throw new InvalidDataException("未找到可核对的钉钉录像。");

    private LoginRequired Login() => new("请在钉钉官网重新扫码。", DingTalkAccount.Authorization(kind));

    private async Task<DingPage?> Visit(Guid id, DingLink? target, bool verifying, CancellationToken ct)
    {
        var browser = Browser(id, target);
        if (browser.RetainedProfile is not { } marker) throw Login();
        var pageUri = Page(target);
        DingPage? result = null;
        bool verified = false;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(35));
        using var slot = await budget.Acquire(pageUri.IdnHost, limit.Token, TransferPurpose.Metadata);
        var cookies = await browser.Reopen(marker, async (context, token) =>
        {
            var page = await context.NewPageAsync();
            var replies = new System.Collections.Concurrent.ConcurrentQueue<IResponse>();
            bool authentication = false;
            static bool SameSite(Uri uri) => uri is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 }
                && uri.IdnHost.EndsWith(".dingtalk.com", StringComparison.Ordinal);

            page.Response += (_, r) =>
            {
                if (r.Request.ResourceType is "xhr" or "fetch" && r.Status == 200 && replies.Count < 64
                    && Uri.TryCreate(r.Url, UriKind.Absolute, out var u) && SameSite(u)
                    && (u.IdnHost == Home.IdnHost || u.IdnHost == pageUri.IdnHost)
                    && r.Headers.TryGetValue("content-type", out var type)
                    && (type.StartsWith("application/json") || type.StartsWith("text/plain"))) replies.Enqueue(r);
            };
            await context.RouteAsync("**/*", route =>
            {
                var r = route.Request;
                if (!Uri.TryCreate(r.Url, UriKind.Absolute, out var u) ||
                    u is not { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 }) return route.AbortAsync();
                if (r.IsNavigationRequest && u.IdnHost == "login.dingtalk.com") authentication = true;
                var allow = r.IsNavigationRequest ? u == pageUri && r.Method == "GET" && r.RedirectedFrom == null :
                    r.ResourceType is "script" or "stylesheet" && (SameSite(u) || u.IdnHost.EndsWith(".alicdn.com"))
                    || r.ResourceType is "xhr" or "fetch" && SameSite(u) && r.Method is "GET" or "POST"
                        && !u.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                        && !u.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);
                return allow ? route.ContinueAsync() : route.AbortAsync();
            });
            await context.SetOfflineAsync(false);
            try
            {
                var response = await page.GotoAsync(pageUri.AbsoluteUri,
                    new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 15000 }).WaitAsync(token);
                if (response?.Status == 401) throw Login();
                if (response?.Status == 403) throw new InvalidDataException("当前账号无权查看该钉钉页面。");
                if (response?.Ok != true) throw new HttpRequestException();
                var until = Stopwatch.StartNew();
                while (until.Elapsed < TimeSpan.FromSeconds(10))
                {
                    if (authentication) throw Login();
                    while (replies.TryDequeue(out var reply))
                    {
                        if (reply.Headers.TryGetValue("content-length", out var length) &&
                            long.TryParse(length, out var size) && size > 2 << 20) continue;
                        var bytes = await reply.BodyAsync().WaitAsync(token);
                        await budget.Wait(bytes.Length, token);
                        if (bytes.Length > 2 << 20) continue;
                        try
                        {
                            using var doc = JsonDocument.Parse(bytes);
                            var root = doc.RootElement;
                            if (root.Child("isLogin").ValueKind == JsonValueKind.False ||
                                root.Child("loggedIn").ValueKind == JsonValueKind.False) throw Login();
                            if (root.Child("isLogin").ValueKind == JsonValueKind.True ||
                                root.Child("loggedIn").ValueKind == JsonValueKind.True) verified = true;
                            if (verifying || target == null) continue;
                            var value = DingTalkResponses.Web(target, root, id.ToString("N"));
                            if (value == null) continue;
                            if (result != null && (result.Scope != value.Scope ||
                                !result.Items.Select(v => (v.Record, v.Media, v.Version, v.Right))
                                    .SequenceEqual(value.Items.Select(v => (v.Record, v.Media, v.Version, v.Right)))))
                                throw new InvalidDataException("钉钉录像的身份或权限信息不一致，请重新核对。");
                            result = value;
                        }
                        catch (JsonException) { }
                    }
                    if (await page.GetByText("退出登录", new() { Exact = true }).First.IsVisibleAsync()) verified = true;
                    if (verified && (verifying || result != null)) break;
                    await Task.Delay(200, token);
                }
                if (!verified && (await page.GetByText("登录", new() { Exact = true }).First.IsVisibleAsync()
                    || await page.GetByText("扫码登录", new() { Exact = true }).First.IsVisibleAsync())) throw Login();
            }
            catch (PlaywrightException) when (authentication) { throw Login(); }
            finally { await context.SetOfflineAsync(true); }
        }, limit.Token);
        ct.ThrowIfCancellationRequested();
        if (cookies.Count == 0) throw Login();
        if (!verified)
            throw new InvalidOperationException("官网未能确认钉钉身份，请核对专用窗口中的登录状态。");
        if (!verifying && result == null)
            throw new InvalidDataException("官网未返回可验证的录像信息，此入口尚未完成在线适配。");
        return result;
    }
}
