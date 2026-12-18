using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using VideoDownload.Infrastructure.Extraction;

namespace VideoDownload.Providers.YouTube;

/// <summary>专用浏览器、验证请求和本机密文存储由站点组装。常规解析器不持有会话。</summary>
public sealed class YouTubeLogin(LocalData data, IExtractionChannel channel) : IDisposable
{
    private readonly YouTubeBrowser browser = new(data);
    private readonly string file = data.Location("youtube.session");
    private readonly HttpClient verifier = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 8 << 20 };
    private sealed record Saved(string Name, string Value, DateTime Until);

    public void Dispose() => verifier.Dispose();

    internal async Task<IYouTubeSession> Open(CancellationToken ct) =>
        new Session(await browser.Open(ct), channel, Verify);

    internal IYouTubeSession? Restore()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            browser.Recover();
            if (!File.Exists(file)) return null;
            var raw = ProtectedData.Unprotect(File.ReadAllBytes(file), "Shiliu/YouTube/v1"u8.ToArray(),
                DataProtectionScope.CurrentUser);
            try
            {
                var jar = new CookieContainer(128, 128, 8192);
                foreach (var row in JsonSerializer.Deserialize<Saved[]>(raw) ?? [])
                    if (row.Until > DateTime.UtcNow && YouTubeBrowser.Allowed(row.Name))
                        jar.Add(new Cookie(row.Name, row.Value, "/", YouTubeBrowser.Home.Host)
                            { Expires = row.Until, Secure = true, HttpOnly = true });
                if (jar.Count > 0) return new Session(jar, channel, Verify);
                Clear();
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException
            or JsonException or CookieException) { }
        return null;
    }

    internal void Clear()
    {
        File.Delete(file);
        File.Delete(file + ".new");
    }

    internal void Save(IYouTubeSession session)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var rows = ((Session)session).Jar.GetCookies(YouTubeBrowser.Home).Cast<Cookie>()
            .Where(c => !c.Expired && c.Expires != DateTime.MinValue)
            .Select(c => new Saved(c.Name, c.Value, c.Expires.ToUniversalTime())).ToArray();
        if (rows.Length == 0) { Clear(); return; }
        var raw = JsonSerializer.SerializeToUtf8Bytes(rows);
        try
        {
            LocalData.Atomic(file, ProtectedData.Protect(raw, "Shiliu/YouTube/v1"u8.ToArray(),
                DataProtectionScope.CurrentUser));
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    private async Task<bool> Verify(CookieContainer jar, CancellationToken ct)
    {
        if (jar.GetCookies(YouTubeBrowser.Home).Count == 0) return false;
        using var request = new HttpRequestMessage(HttpMethod.Get, YouTubeBrowser.Home);
        request.Headers.Add("Cookie", jar.GetCookieHeader(YouTubeBrowser.Home));
        using var response = await verifier.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync(ct);
        var flags = Regex.Matches(text, "\"LOGGED_IN\"\\s*:\\s*(true|false)", RegexOptions.NonBacktracking)
            .Select(m => m.Groups[1].Value).Distinct().ToArray();
        return flags switch
        {
            ["true"] => true,
            ["false"] => false,
            _ => throw new InvalidDataException("官网未返回明确的登录状态，请稍后重试。")
        };
    }

    private sealed class Session(CookieContainer cookies, IExtractionChannel channel,
        Func<CookieContainer,CancellationToken,Task<bool>> verify) : IYouTubeSession
    {
        internal CookieContainer Jar { get; } = cookies;
        private readonly CancellationTokenSource lifetime = new();
        public void Dispose() => lifetime.Cancel();

        public async Task<bool> Verify(CancellationToken token)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token,token);
            return await verify(Jar,linked.Token);
        }

        private async Task<T> Run<T>(ExtractionScope scope, Uri page,
            Func<MediaExtractor,CancellationToken,Task<T>> action, CancellationToken token)
        {
            if (page.GetLeftPart(UriPartial.Authority) != YouTubeBrowser.Home.GetLeftPart(UriPartial.Authority)
                || page.AbsolutePath != (scope == YouTubeSite.ItemScope ? "/watch" : "/playlist"))
                throw new ExtractionException(ExtractionError.Blocked);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token,token);
            var ct = linked.Token;
            if (!await Verify(ct)) throw new LoginRequired("登录状态已过期。", YouTubeSite.SiteId);
            var reader = new MediaExtractor(channel,new SiteGrant(scope,page,Jar));
            return await action(reader,ct);
        }

        public Task<PlaybackItem> Item(Uri page,CancellationToken token) =>
            Run(YouTubeSite.ItemScope,page,(reader,ct) => reader.Item(YouTubeSite.ItemScope,page,ct),token);
        public Task<MediaPage> Page(Uri page,int offset,int count,CancellationToken token) =>
            Run(YouTubeSite.ListScope,page,(reader,ct) => reader.Page(YouTubeSite.ListScope,page,offset,count,ct),token);
    }
}
