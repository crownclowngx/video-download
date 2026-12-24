using System.Net;
using System.Security.Cryptography;
using VideoDownload.Infrastructure.Extraction;

namespace VideoDownload.Providers.Xiaohongshu;

public sealed class XiaohongshuAccount : IAuthProvider
{
    private static readonly Uri Home = new("https://www.xiaohongshu.com/explore");
    private static readonly byte[] Entropy = "Shiliu/Xiaohongshu/v1"u8.ToArray();
    private readonly Func<CancellationToken, Task<CookieContainer>> open;
    private readonly IExtractionChannel channel;
    private readonly XiaohongshuLinks links;
    private readonly string file;
    private readonly object gate = new();
    private long generation;
    private Session? current;
    private sealed record Entry(string Name, string Value, DateTime Until)
    {
        public override string ToString() => Name;
    }
    private sealed record Session(string Id, Entry[] Entries);
    public string Name => "小红书";
    public string Site => XiaohongshuSite.SiteId;
    public string Method => "专用浏览器登录";
    public string? Account { get; private set; }

    private static bool Allowed(string name) => name is "web_session" or "a1" or "webId" or "webBuild" or "xsecappid";

    public XiaohongshuAccount(LocalData data, IExtractionChannel channel, XiaohongshuLinks links,
        Func<CancellationToken, Task<CookieContainer>>? authorize = null)
    {
        this.channel = channel;
        this.links = links;
        var browser = new IsolatedEdge(data, "xiaohongshu-login", Home, Home,
            (domain, name) => (domain is ".xiaohongshu.com" or "xiaohongshu.com" or "www.xiaohongshu.com") && Allowed(name));
        open = authorize ?? browser.Open;
        file = data.Location("xiaohongshu.session");
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            browser.Recover();
            if (!File.Exists(file)) return;
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(file), Entropy, DataProtectionScope.CurrentUser);
            try
            {
                if (JsonSerializer.Deserialize<Session>(bytes) is { Id: not null, Entries: not null } saved
                    && XiaohongshuLinks.ValidId(saved.Id) && Jar(saved).GetCookies(Home)["web_session"] != null)
                {
                    current = saved;
                    Account = "等待官网复验";
                }
                else Clear();
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException
            or JsonException or CookieException) { }
    }

    private static CookieContainer Jar(Session session)
    {
        var jar = new CookieContainer();
        foreach (var c in session.Entries.Where(c => Allowed(c.Name) && c.Value.Length > 0
            && (c.Until == DateTime.MinValue || c.Until > DateTime.UtcNow)))
            jar.Add(new Cookie(c.Name, c.Value, "/", Home.Host) { Secure = true, Expires = c.Until });
        return jar;
    }

    private static ExtractionScope Scope(Uri target) => new("XiaoHongShu", [target.GetLeftPart(UriPartial.Path)]);

    private async Task<string?> Verify(Session session, CancellationToken ct)
    {
        var jar = Jar(session);
        if (jar.GetCookies(Home)["web_session"] == null) return null;
        var scope = Scope(Home);
        var extractor = new MediaExtractor(channel, new SiteGrant(scope, Home, jar));
        try
        {
            var id = await extractor.Identity(scope, Home, ct);
            if (!XiaohongshuLinks.ValidId(id)) throw new ExtractionException(ExtractionError.Unverified);
            return id;
        }
        catch (ExtractionException e) when (e.Error == ExtractionError.Restricted) { return null; }
    }

    public async Task Login(IProgress<LoginStep> steps, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        long attempt;
        lock (gate) attempt = ++generation;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(8));
        var ct = timeout.Token;
        steps.Report(new("请在专用 Edge 中登录小红书，确认已进入官网后关闭该窗口。拾流将复验身份并加密保存本站持久会话。请勿开启同步或保存密码。"));
        try
        {
            var cookies = (await open(ct)).GetCookies(Home).Cast<Cookie>()
                .Where(c => Allowed(c.Name) && c.Path == "/" && !c.Expired)
                .Select(c => new Entry(c.Name, c.Value, c.Expires == DateTime.MinValue
                    ? DateTime.MinValue : c.Expires.ToUniversalTime())).ToArray();
            ct.ThrowIfCancellationRequested();
            steps.Report(new("正在复验小红书官网身份…"));
            var id = await Verify(new("", cookies), ct)
                ?? throw new InvalidOperationException("官网未确认小红书登录，请完成登录后再关闭专用窗口。");
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                if (generation != attempt) throw new InvalidOperationException("登录请求已失效。");
                var persistent = cookies.Where(c => c.Until > DateTime.UtcNow).ToArray();
                if (persistent.Any(c => c.Name == "web_session"))
                {
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(new Session(id, persistent));
                    try { LocalData.Atomic(file, ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser)); }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                }
                else File.Delete(file);
                if (current != null && current.Id != id) links.Clear();
                current = new(id, cookies);
                Account = "已验证账号 · " + id[^4..];
                generation++;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("小红书登录超时，请重试。");
        }
    }

    public async Task<bool> Validate(CancellationToken token)
    {
        Session? saved;
        lock (gate) saved = current;
        if (saved == null) return false;
        var id = await Verify(saved, token);
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(current, saved)) return current != null;
            if (id != saved.Id) { Clear(); return false; }
            Account = "已验证账号 · " + id[^4..];
            return true;
        }
    }

    internal async Task<PlaybackItem> Read(Uri page, IMediaExtractor guest, CancellationToken ct)
    {
        Session? saved;
        lock (gate) saved = current;
        var scope = Scope(page);
        async Task<PlaybackItem> Extract(Session? identity)
        {
            var jar = identity == null ? null : Jar(identity);
            if (jar != null && jar.GetCookies(Home)["web_session"] == null)
                throw new ExtractionException(ExtractionError.Restricted);
            var extractor = identity == null ? guest : new MediaExtractor(channel, new SiteGrant(scope, page, jar!, identity.Id));
            var item = await extractor.Item(scope, page, ct);
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(current, identity)) throw new InvalidOperationException("小红书身份已变化，请重新解析。");
                if (identity != null) Account = "已验证账号 · " + identity.Id[^4..];
                if (item.Id == page.Segments[^1]) links.Remember(item.Id, page);
            }
            return item;
        }
        try { return await Extract(saved); }
        catch (ExtractionException e) when (e.Error == ExtractionError.Restricted)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate)
                if (!ReferenceEquals(current, saved)) throw new InvalidOperationException("小红书身份已变化，请重新解析。");
            if (saved != null && await Validate(ct))
                throw new InvalidDataException("小红书账号已登录，仍无法访问该笔记。请核对权限或更换账号。");
            if (saved != null)
            {
                // 身份过期不阻断公开笔记，只允许重试一次原站访客解析。
                try { return await Extract(null); }
                catch (ExtractionException failure) when (failure.Error == ExtractionError.Restricted) { }
            }
            throw new LoginRequired("请登录小红书后再访问这条笔记。", Site);
        }
    }

    private void Clear()
    {
        current = null;
        Account = null;
        links.Clear();
        File.Delete(file);
        File.Delete(file + ".new");
    }

    public void Logout() { lock (gate) { generation++; Clear(); } }
}
