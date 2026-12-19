using System.Net;
using System.Security.Cryptography;

namespace VideoDownload.Providers.Vimeo;

// 登录独立于媒体能力。只在拾流的临时网页完成官网交互，复验不跟随重定向。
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
    public string Method => "网页登录";
    public string? Account { get; private set; }

    public VimeoAccount(LocalData data)
    {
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
        var page = new WebLoginPage(new(Home,"log_in"), ["vimeo.com","www.vimeo.com"], Home);
        const string waiting = "请在 Vimeo 官网登录。验证后仅在本机加密保存本站持久会话。";
        steps.Report(new(waiting, Web: page));
        try
        {
            var browser = await page.Opened(ct);
            while (true)
            {
                var message = waiting;
                var jar = await browser.Session([Home],ct);
                if (jar.GetCookies(Home)["vimeo"] is { Expired: false, Value.Length: > 0 } cookie)
                {
                    var next = new Session(cookie.Value, cookie.Expires == DateTime.MinValue
                        ? DateTime.MinValue : cookie.Expires.ToUniversalTime());
                    bool valid = false;
                    try { valid = await Verify(next,ct); }
                    catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException
                        or JsonException or InvalidDataException or OperationCanceledException)
                    {
                        message = "尚未获得官网确认，将自动复验。请勿重复提交登录信息。";
                    }
                    if (valid)
                    {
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
                        return;
                    }
                }
                steps.Report(new(message, Web: page));
                await browser.WaitForCheck(ct);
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
