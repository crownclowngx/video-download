using System.Net;
using System.Security.Cryptography;

namespace VideoDownload.Providers.NetEase;

/// <summary>登录、目录和实际取址共用同一站点实例。新身份验证通过前不覆盖原会话。</summary>
public abstract class CourseAccount(CourseHttp http, LocalData data, string site) : IAuthProvider
{
    public string Site => site;
    public abstract string Name { get; }
    public string Method => "网页登录";
    public string? Account { get; private set; }
    protected abstract Uri LoginUri { get; }
    protected virtual Uri? Alternate => null;
    protected abstract Uri[] SessionUris { get; }
    protected abstract Task<string?> Verify(CookieContainer jar, CancellationToken ct);

    private readonly object gate = new();
    private string Path => data.Location(site + ".session");
    private CookieContainer current = new();
    private long generation;
    internal long Version { get { lock (gate) return generation; } }
    private CookieContainer Current { get { lock (gate) return current; } }

    protected Task<string> Get(Uri address, CookieContainer jar, CancellationToken ct) =>
        http.Text(address, new Uri(LoginUri.GetLeftPart(UriPartial.Authority)), jar, null, ct);

    public async Task Login(IProgress<LoginStep> steps, CancellationToken token)
    {
        long attempt;
        lock (gate)
            attempt = ++generation;
        var page = new WebLoginPage(LoginUri, [
            ..SessionUris.Select(uri => uri.IdnHost), LoginUri.IdnHost,
            "reg.163.com", "dl.reg.163.com", "id.163.com", "open.weixin.qq.com",
            "graph.qq.com", "api.weibo.com", "passport.weibo.com"
        ], Alternate);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(6));
        var ct = timeout.Token;
        const string waiting = "请在官网完成登录，验证后自动返回。";
        steps.Report(new(waiting, Web: page));
        try
        {
            var browser = await page.Opened(ct);
            while (true)
            {
                var jar = await browser.Session(SessionUris, ct);
                string? name = null;
                var message = waiting;
                if (jar.Count > 0)
                {
                    try { name = await Verify(jar, ct); }
                    catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException
                        or JsonException or InvalidDataException or OperationCanceledException)
                    {
                        message = "暂时无法验证身份，将自动重试。";
                    }
                }
                if (name != null)
                {
                    lock (gate)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (generation != attempt)
                            throw new OperationCanceledException(ct);
                        Save(jar);
                        generation++;
                        current = jar;
                        Account = name;
                    }
                    return;
                }
                steps.Report(new(message, Web: page));
                await browser.WaitForCheck(ct);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("本次登录已结束，请重新登录。");
        }
    }

    public async Task<bool> Validate(CancellationToken token)
    {
        long version;
        CookieContainer jar;
        lock (gate)
        {
            version = generation;
            jar = current;
        }
        if (jar.Count == 0)
            return false;
        var name = await Verify(jar, token);
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (version != generation || current != jar)
                return Account != null;
            if (name == null)
                Logout();
            else
            {
                Save(jar);
                Account = name;
            }
            return name != null;
        }
    }

    public void Logout()
    {
        lock (gate)
        {
            generation++;
            File.Delete(Path);
            current = new();
            Account = null;
        }
    }

    // 只保留官方授权的持久 Cookie。会话型 Cookie 留在当前进程，保留原域、路径和到期时间。
    private record Saved(string Name, string Value, string Domain, string Path, DateTime Expires,
        bool Secure, bool HttpOnly);

    protected void Restore()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(Path))
            return;
        try
        {
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(Path), System.Text.Encoding.UTF8.GetBytes(Site),
                DataProtectionScope.CurrentUser);
            var jar = new CookieContainer(512, 128, 8192);
            foreach (var c in JsonSerializer.Deserialize<Saved[]>(bytes) ?? [])
                if (c.Expires.ToUniversalTime() > DateTime.UtcNow)
                    jar.Add(new Cookie(c.Name, c.Value, c.Path, c.Domain)
                        { Secure = c.Secure, HttpOnly = c.HttpOnly, Expires = c.Expires });
            if (jar.Count > 0)
            {
                current = jar;
                Account = "等待验证";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException
            or JsonException or CookieException) { }
    }

    private void Save(CookieContainer jar)
    {
        if (!OperatingSystem.IsWindows())
            return;
        var saved = jar.GetAllCookies().Cast<Cookie>().Where(c => !c.Expired && c.Expires != DateTime.MinValue)
            .Select(c => new Saved(c.Name, c.Value, c.Domain, c.Path, c.Expires, c.Secure, c.HttpOnly)).ToArray();
        if (saved.Length == 0)
            File.Delete(Path);
        else
            LocalData.Atomic(Path, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(saved),
                System.Text.Encoding.UTF8.GetBytes(Site), DataProtectionScope.CurrentUser));
    }

    internal async Task<string> Request(Uri uri, Uri referer, HttpContent? body, CancellationToken ct)
    {
        var jar = Current;
        if (!SessionUris.Any(x => x.IdnHost == uri.IdnHost) || uri.Scheme != "https" || !uri.IsDefaultPort)
            throw new InvalidOperationException("课程请求地址无效。");
        try
        {
            var result = await http.Text(uri, referer, jar, body, ct, () =>
            {
                lock (gate)
                    if (jar == current && Account != null)
                        Save(jar);
            });
            if (jar != Current)
                throw new InvalidDataException("当前账号已变化，请重新检查课程。");
            return result;
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new LoginRequired("请登录后重新读取课程。", Site);
        }
    }
}
