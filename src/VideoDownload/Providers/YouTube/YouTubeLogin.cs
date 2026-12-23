using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using VideoDownload.Infrastructure.Extraction;

namespace VideoDownload.Providers.YouTube;

/// <summary>专用浏览器、验证请求和本机密文存储由站点组装。常规解析器不持有会话。</summary>
public sealed class YouTubeLogin(LocalData data, IExtractionChannel channel, HttpMessageHandler? handler = null) : IDisposable
{
    private readonly YouTubeBrowser browser = new(data);
    private readonly string file = data.Location("youtube.session");
    private string Suspended => file + ".suspended";
    internal bool NeedsConfirmation
    {
        get
        {
            try { return File.Exists(Suspended) || browser.HasProfile; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
    }
    internal readonly YouTubeLoginDiagnostics Diagnostics = new(data);
    private readonly HttpClient verifier = new(handler ?? new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 8 << 20 };
    private sealed record Saved(string Name, string Value, DateTime Until);

    public void Dispose() => verifier.Dispose();

    internal async Task<IYouTubeSession> Open(CancellationToken ct) =>
        new Session(await browser.Open(ct), channel, this);

    internal IYouTubeSession? Restore()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { browser.Recover(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        try
        {
            var raw = ProtectedData.Unprotect(File.ReadAllBytes(file), "Shiliu/YouTube/v1"u8.ToArray(),
                DataProtectionScope.CurrentUser);
            try
            {
                var rows = JsonSerializer.Deserialize<Saved[]>(raw) ?? [];
                var jar = YouTubeCookies.Create(rows
                    .Where(row => row.Until > DateTime.UtcNow && YouTubeBrowser.Allowed(row.Name))
                    .Select(row => YouTubeCookies.Make(row.Name, row.Value, row.Until)));
                if (jar.Count > 0)
                {
                    Diagnostics.Record(LoginEvent.Restored, jar);
                    return new Session(jar, channel, this) { SavedJar = jar };
                }
                Clear(LoginEvent.LocalExpired);
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }
        catch (FileNotFoundException) { Diagnostics.Record(LoginEvent.Missing); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException
            or JsonException or CookieException) { Diagnostics.Record(LoginEvent.RestoreFailed); }
        return null;
    }

    internal void Clear(LoginEvent reason)
    {
        File.Delete(file);
        File.Delete(file + ".new");
        File.Delete(Suspended);
        if (reason == LoginEvent.Logout) browser.Forget();
        Diagnostics.Record(reason);
    }

    // 官网连续否定后隔离整份密文。重开也不再签发授权，只有用户主动确认才能换入新会话。
    internal void Invalidate(IYouTubeSession session)
    {
        if (((Session)session).Jar.GetCookies(YouTubeBrowser.Home).Count == 0)
        {
            Clear(LoginEvent.LocalExpired);
            return;
        }
        if (File.Exists(file)) File.Move(file, Suspended, true);
        Diagnostics.Record(LoginEvent.ConfirmationRequired);
    }

    internal void Save(IYouTubeSession session)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var active = (Session)session;
        if (active.SavedJar == active.Jar) return;
        var rows = active.Jar.GetCookies(YouTubeBrowser.Home).Cast<Cookie>()
            .Where(c => !c.Expired && c.Expires != DateTime.MinValue)
            .Select(c => new Saved(c.Name, c.Value, c.Expires.ToUniversalTime())).ToArray();
        if (rows.Length == 0)
        {
            Clear(LoginEvent.NoPersistentCookies);
            active.SavedJar = active.Jar;
            return;
        }
        var raw = JsonSerializer.SerializeToUtf8Bytes(rows);
        try
        {
            LocalData.Atomic(file, ProtectedData.Protect(raw, "Shiliu/YouTube/v1"u8.ToArray(),
                DataProtectionScope.CurrentUser));
            File.Delete(Suspended);
            active.SavedJar = active.Jar;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Diagnostics.Record(LoginEvent.SaveFailed);
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    internal void LoggedIn(IYouTubeSession session) => Diagnostics.Record(LoginEvent.LoggedIn, ((Session)session).Jar);

    internal bool CanReuse(IYouTubeSession session) => DateTime.UtcNow < ((Session)session).RefreshBy;

    private async Task<CookieContainer?> Check(CookieContainer jar, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, YouTubeBrowser.Home);
        request.Headers.CacheControl = new() { NoCache = true };
        request.Headers.Add("Cookie", jar.GetCookieHeader(YouTubeBrowser.Home));
        using var response = await verifier.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync(ct);
        var flags = Regex.Matches(text, "\"LOGGED_IN\"\\s*:\\s*(true|false)", RegexOptions.NonBacktracking)
            .Select(m => m.Groups[1].Value).Distinct().ToArray();
        if (flags is not ["true"] && (text.Contains("g-recaptcha", StringComparison.OrdinalIgnoreCase)
            || text.Contains("/sorry/index", StringComparison.OrdinalIgnoreCase)))
            throw new ExtractionException(ExtractionError.Challenge);
        if (flags is ["false"]) return null;
        if (flags is not ["true"]) throw new InvalidDataException("官网未返回明确的登录状态，请稍后重试。");
        var updated = YouTubeCookies.Update(jar, response, out var updates);
        Diagnostics.Record(updated == jar ? LoginEvent.Verified : LoginEvent.Rotated, updated, updates);
        return updated;
    }

    private sealed class Session(CookieContainer cookies, IExtractionChannel channel,
        YouTubeLogin owner) : IYouTubeSession
    {
        internal CookieContainer Jar { get; private set; } = cookies;
        internal CookieContainer? SavedJar { get; set; }
        internal DateTime RefreshBy { get; private set; }
        private readonly CancellationTokenSource lifetime = new();
        public void Dispose() => lifetime.Cancel();

        public async Task<bool> Verify(CancellationToken token)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token,token);
            var ct = linked.Token;
            try
            {
                if (Jar.GetCookies(YouTubeBrowser.Home).Count == 0) return false;
                var next = await owner.Check(Jar, ct);
                if (next == null)
                {
                    owner.Diagnostics.Record(LoginEvent.Negative, Jar);
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                    next = await owner.Check(Jar, ct);
                }
                ct.ThrowIfCancellationRequested();
                if (next == null) return false;
                Jar = next;
                var active = Jar.GetCookies(YouTubeBrowser.Home).Cast<Cookie>().ToArray();
                RefreshBy = active.Where(c => c.Expires != DateTime.MinValue)
                    .Select(c => c.Expires.ToUniversalTime()).DefaultIfEmpty(DateTime.MaxValue).Min();
                return active.Length > 0;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                owner.Diagnostics.Record(e switch
                {
                    ExtractionException { Error: ExtractionError.Challenge } => LoginEvent.Challenge,
                    HttpRequestException or OperationCanceledException => LoginEvent.NetworkError,
                    _ => LoginEvent.Uncertain
                }, Jar);
                throw;
            }
        }

        private async Task<T> Run<T>(ExtractionScope scope, Uri page,
            Func<MediaExtractor,CancellationToken,Task<T>> action, CancellationToken token)
        {
            if (page.GetLeftPart(UriPartial.Authority) != YouTubeBrowser.Home.GetLeftPart(UriPartial.Authority)
                || page.AbsolutePath != (scope == YouTubeSite.ItemScope ? "/watch" : "/playlist"))
                throw new ExtractionException(ExtractionError.Blocked);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token,token);
            var ct = linked.Token;
            ct.ThrowIfCancellationRequested();
            var reader = new MediaExtractor(channel,new SiteGrant(scope,page,Jar));
            return await action(reader,ct);
        }

        public Task<PlaybackItem> Item(Uri page,CancellationToken token) =>
            Run(YouTubeSite.ItemScope,page,(reader,ct) => reader.Item(YouTubeSite.ItemScope,page,ct),token);
        public Task<MediaPage> Page(Uri page,int offset,int count,CancellationToken token) =>
            Run(YouTubeSite.ListScope,page,(reader,ct) => reader.Page(YouTubeSite.ListScope,page,offset,count,ct),token);
    }
}
