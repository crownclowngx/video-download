using System.Net;
using System.Security.Cryptography;

namespace VideoDownload.Providers.Vimeo;

// 登录独立于媒体能力。官网及第三方登录交给独立 Edge 窗口，复验不跟随重定向。
public sealed class VimeoAccount : IAuthProvider, IDisposable
{
    private static readonly Uri Home = new("https://vimeo.com/");
    private static readonly Uri Viewer = new(Home, "_next/viewer");
    private readonly HttpClient http = new(new HttpClientHandler
    {
        UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1 << 20 };
    private readonly object gate = new();
    private readonly string file;
    private long generation;
    private sealed record Session(string Value, DateTime Until)
    {
        public override string ToString() => "Vimeo";
    }
    private Session? current;
    public string Name => "Vimeo";
    public string Site => VimeoSite.SiteId;
    public string Method => "专用浏览器登录";
    public string? Account { get; private set; }

    private readonly Func<CancellationToken, Task<CookieContainer>> open;

    public VimeoAccount(LocalData data, Func<CancellationToken, Task<CookieContainer>>? authorize = null)
    {
        var browser = new IsolatedEdge(data, "vimeo-login", new(Home,"log_in"), Home,
            (domain, name) => (domain is ".vimeo.com" or "vimeo.com") && name == "vimeo");
        open = authorize ?? browser.Open;
        if (OperatingSystem.IsWindows())
        {
            try { browser.Recover(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        file = data.Location("vimeo.session");
        if (!OperatingSystem.IsWindows() || !File.Exists(file)) return;
        try
        {
            var raw = ProtectedData.Unprotect(File.ReadAllBytes(file), "Shiliu/Vimeo/v1"u8.ToArray(),
                DataProtectionScope.CurrentUser);
            try
            {
                if (JsonSerializer.Deserialize<Session>(raw) is { } saved && saved.Until > DateTime.UtcNow
                    && !string.IsNullOrEmpty(saved.Value))
                {
                    current = saved;
                    Account = "等待官网复验";
                }
                else Clear();
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or JsonException) { }
    }

    private async Task<bool> Verify(Session session,CancellationToken ct)
    {
        if (session.Until != DateTime.MinValue && session.Until <= DateTime.UtcNow) return false;
        using var request = new HttpRequestMessage(HttpMethod.Get,Viewer);
        request.Headers.Add("Accept","application/json");
        request.Headers.Add("Cookie","vimeo=" + session.Value);
        using var response = await http.SendAsync(request,ct);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        if (json.RootElement.TryGetProperty("user",out var user))
        {
            if (user.ValueKind == JsonValueKind.Null) return false;
            if (user.ValueKind == JsonValueKind.Object && user.TryGetProperty("id",out var id)
                && long.TryParse(id.ToString(),out var number) && number > 0) return true;
        }
        throw new InvalidDataException("官网未确认当前 Vimeo 身份。");
    }

    public async Task Login(IProgress<LoginStep> steps,CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        long attempt;
        lock (gate) attempt = ++generation;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var ct = timeout.Token;
        steps.Report(new("请在专用 Edge 窗口登录 Vimeo，可选择 Google。返回 Vimeo 后关闭本次专用窗口，拾流将复验并在本机加密保存 Vimeo 持久会话。请勿开启同步或保存密码。"));
        try
        {
            var jar = await open(ct);
            ct.ThrowIfCancellationRequested();
            if (jar.GetCookies(Home)["vimeo"] is not { Expired: false, Value.Length: > 0 } cookie)
                throw new InvalidOperationException("未确认 Vimeo 登录。请完成授权并返回 Vimeo 官网后再关闭专用窗口。");
            var next = new Session(cookie.Value, cookie.Expires == DateTime.MinValue
                ? DateTime.MinValue : cookie.Expires.ToUniversalTime());
            steps.Report(new("正在复验 Vimeo 身份…"));
            if (!await Verify(next,ct))
                throw new InvalidOperationException("官网未确认当前 Vimeo 身份，请重新登录。");
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                if (generation != attempt) throw new InvalidOperationException("登录请求已失效。");
                if (next.Until == DateTime.MinValue) Clear();
                else
                {
                    var raw = JsonSerializer.SerializeToUtf8Bytes(next);
                    try
                    {
                        LocalData.Atomic(file, ProtectedData.Protect(raw, "Shiliu/Vimeo/v1"u8.ToArray(),
                            DataProtectionScope.CurrentUser));
                    }
                    finally { CryptographicOperations.ZeroMemory(raw); }
                }
                current = next;
                Account = "已验证账号";
                generation++;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("Vimeo 登录已超时，请重试。");
        }
    }

    public async Task<bool> Validate(CancellationToken token)
    {
        Session? session;
        lock (gate) session = current;
        if (session == null) return false;
        var valid = await Verify(session,token);
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(current,session)) return current != null;
            if (valid) Account = "已验证账号";
            else Clear();
            return valid;
        }
    }

    // 仅本次播放器读取可接收本站会话。换号或退出时丢弃在途结果。
    internal async Task<string> Player(Func<string?, Task<string>> read, CancellationToken ct)
    {
        Session? saved;
        lock (gate) saved = current;
        if (saved != null && !await Validate(ct))
            throw new LoginRequired("Vimeo 登录已过期，请重新登录。", Site);
        Check();
        var result = await read(saved?.Value);
        Check();
        return result;

        void Check()
        {
            ct.ThrowIfCancellationRequested();
            lock (gate)
                if (!ReferenceEquals(current, saved))
                    throw new InvalidOperationException("Vimeo 身份已变化，请重新核对。");
        }
    }

    private void Clear()
    {
        File.Delete(file);
        File.Delete(file + ".new");
        current = null;
        Account = null;
    }

    public void Logout() { lock (gate) { generation++; Clear(); } }
    public void Dispose() => http.Dispose();
}
