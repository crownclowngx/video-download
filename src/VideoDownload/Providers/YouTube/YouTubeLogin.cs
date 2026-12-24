using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using VideoDownload.Infrastructure.Extraction;

namespace VideoDownload.Providers.YouTube;

/// <summary>专用浏览器、验证请求和本机密文存储由站点组装。常规解析器不持有会话。</summary>
public sealed partial class YouTubeLogin(LocalData data, IExtractionChannel channel, HttpMessageHandler? handler = null,
    IYouTubeBrowser? browser = null, YouTubeRecoveryMode recovery = YouTubeRecoveryMode.Disabled,
    TimeProvider? clock = null) : IDisposable
{
    internal TimeProvider Clock { get; } = clock ?? TimeProvider.System;
    private readonly IYouTubeBrowser edge = browser ?? new YouTubeBrowser(data);
    private readonly YouTubeRecovery bindings = new(data, recovery);
    private readonly string file = data.Location("youtube.session");
    private string Suspended => file + ".suspended";
    private string LogoutPending => file + ".logout";
    internal bool NeedsConfirmation
    {
        get
        {
            try { return !File.Exists(LogoutPending) && (File.Exists(Suspended) || edge.Profile != null); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
    }
    internal readonly YouTubeLoginDiagnostics Diagnostics = new(data, recovery);
    private readonly HttpClient verifier = new(handler ?? new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 8 << 20 };
    private sealed record Saved(string Name, string Value, DateTime Until);

    public void Dispose() => verifier.Dispose();

    internal async Task<IYouTubeSession> Open(CancellationToken ct)
    {
        FinishLogout();
        var cookies = await edge.Open(ct);
        return new Session(cookies, channel, this) { ManualProfile = bindings.Enabled ? edge.Profile : null };
    }

    internal IYouTubeSession? Restore()
    {
        Diagnostics.Record(LoginEvent.StoreOpened);
        if (!OperatingSystem.IsWindows()) return null;
        try { edge.Recover(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        try
        {
            FinishLogout();
            var snapshot = File.ReadAllBytes(file);
            var raw = ProtectedData.Unprotect(snapshot, "Shiliu/YouTube/v1"u8.ToArray(),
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
                    return new Session(jar, channel, this) { SavedJar = jar, Binding = bindings.Read(snapshot) };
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

    internal void Clear(LoginEvent reason, bool waitForBrowser = false)
    {
        if (reason == LoginEvent.Logout) LocalData.Atomic(LogoutPending, []);
        if (reason == LoginEvent.Logout && !waitForBrowser) FinishLogout();
        else DeleteSession();
        Diagnostics.Record(reason);
    }

    private void DeleteSession()
    {
        bindings.Write(null);
        File.Delete(file);
        File.Delete(file + ".new");
        File.Delete(Suspended);
    }

    // 恢复实例可能仍持有目录锁。退出先撤销资格，释放后或下次启动再清理，不能重新认领旧环境。
    internal void FinishLogout()
    {
        if (!File.Exists(LogoutPending)) return;
        DeleteSession();
        edge.Forget();
        File.Delete(LogoutPending);
    }

    // 隔离文件永不重新签发。只有明确的双重否定能为同一份已绑定快照留下恢复资格。
    internal void Invalidate(IYouTubeSession session)
    {
        if (((Session)session).Jar.GetCookies(YouTubeBrowser.Home).Count == 0)
        {
            Clear(LoginEvent.LocalExpired);
            return;
        }
        if (File.Exists(file))
        {
            File.Move(file, Suspended, true);
            var active = (Session)session;
            if (active.Binding is { } binding && binding.Matches(File.ReadAllBytes(Suspended)))
                bindings.Write(binding with { State = binding.State == RecoveryState.Active && active.DoubleNegative
                    ? RecoveryState.Eligible : RecoveryState.Manual });
        }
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
            if (active.Binding?.State == RecoveryState.AwaitingRequest || active.Binding?.Mode == YouTubeRecoveryMode.Scheduled)
                throw new InvalidDataException("恢复会话无法持久保存，请在设置中确认账号。");
            Clear(LoginEvent.NoPersistentCookies);
            active.SavedJar = active.Jar;
            return;
        }
        var raw = JsonSerializer.SerializeToUtf8Bytes(rows);
        try
        {
            var snapshot = ProtectedData.Protect(raw, "Shiliu/YouTube/v1"u8.ToArray(), DataProtectionScope.CurrentUser);
            var binding = active.Binding;
            if (active.ManualProfile is { } id && active.Identity != null && edge.Profile == id)
                binding = new(id, recovery, active.Identity, "", RecoveryState.Active,
                    RefreshAt: recovery == YouTubeRecoveryMode.Scheduled ? NextRefresh : default);
            if (binding != null)
                binding = binding with { Snapshot = Convert.ToHexString(SHA256.HashData(snapshot)) };
            // 先准备绑定，再替换活动密文。中断时摘要不符，不能凭孤立的绑定拉起浏览器。
            bindings.Write(binding);
            LocalData.Atomic(file, snapshot);
            active.Binding = binding;
            active.ManualProfile = null;
            active.SavedJar = active.Jar;
            File.Delete(Suspended);
            Diagnostics.Record(LoginEvent.SnapshotSaved, active.Jar);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Diagnostics.Record(LoginEvent.SaveFailed);
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    internal void LoggedIn(IYouTubeSession session)
    {
        var active = (Session)session;
        Diagnostics.Record(LoginEvent.LoggedIn, active.Jar);
        if (bindings.Enabled)
            Diagnostics.Record(active.Binding == null ? LoginEvent.IdentityUnconfirmed : LoginEvent.RecoveryBound);
    }

    internal bool CanReuse(IYouTubeSession session) => DateTime.UtcNow < ((Session)session).RefreshBy;

    private async Task<CookieContainer?> Check(Session session, int attempt, CancellationToken ct)
    {
        var jar = session.Jar;
        var stage = session.CheckStage;
        var started = Stopwatch.GetTimestamp();
        HttpStatusCode? status = null;
        void Report(LoginEvent reason, CookieContainer? result = null, CookieChanges? changes = null) =>
            Diagnostics.Record(reason, result ?? jar, changes, stage, attempt: attempt, status: status, started: started);

        using var request = new HttpRequestMessage(HttpMethod.Get, YouTubeBrowser.Home);
        request.Headers.CacheControl = new() { NoCache = true };
        request.Headers.Add("Cookie", jar.GetCookieHeader(YouTubeBrowser.Home));
        try
        {
            using var response = await verifier.SendAsync(request, ct);
            status = response.StatusCode;
            response.EnsureSuccessStatusCode();
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!IsLoggedIn(text))
            {
                Report(attempt == 1 ? LoginEvent.Negative : LoginEvent.NegativeConfirmed);
                return null;
            }
            if (session.ManualProfile != null || session.Binding != null)
            {
                session.Identity = YouTubeIdentity.Read(text);
                if (session.Binding != null && session.Binding.Identity != session.Identity)
                    throw new ExtractionException(ExtractionError.Unverified);
            }
            var updated = YouTubeCookies.Update(jar, response, out var changes);
            Report(updated == jar ? LoginEvent.Verified : LoginEvent.Rotated, updated, changes);
            return updated;
        }
        catch (Exception e)
        {
            Report(YouTubeLoginDiagnostics.Failure(e, ct, stage));
            throw;
        }
    }

    internal static bool IsLoggedIn(string text)
    {
        var flags = Regex.Matches(text, "\"LOGGED_IN\"\\s*:\\s*(true|false)", RegexOptions.NonBacktracking)
            .Select(m => m.Groups[1].Value).Distinct().ToArray();
        if (flags is not ["true"] && (text.Contains("g-recaptcha", StringComparison.OrdinalIgnoreCase)
            || text.Contains("/sorry/index", StringComparison.OrdinalIgnoreCase)))
            throw new ExtractionException(ExtractionError.Challenge);
        if (flags is ["false"]) return false;
        if (flags is not ["true"]) throw new InvalidDataException("官网未返回明确的登录状态，请稍后重试。");
        return true;
    }

    private sealed class Session(CookieContainer cookies, IExtractionChannel channel,
        YouTubeLogin owner) : IYouTubeSession
    {
        internal CookieContainer Jar { get; private set; } = cookies;
        internal CookieContainer? SavedJar { get; set; }
        internal Guid? ManualProfile { get; set; }
        internal string? Identity { get; set; }
        internal RecoveryBinding? Binding { get; set; }
        internal LoginStage CheckStage => Binding?.State == RecoveryState.AwaitingRequest
            ? LoginStage.RecoveryHome : LoginStage.Home;
        internal bool DoubleNegative { get; private set; }
        internal DateTime RefreshBy { get; private set; }
        // 保留会话实例，已发出的同身份请求可正常结束。后续请求才使用新快照。
        internal void Adopt(Session next)
        {
            Jar = next.Jar;
            SavedJar = next.SavedJar;
            Binding = next.Binding;
            Identity = next.Identity;
            RefreshBy = next.RefreshBy;
        }
        private readonly CancellationTokenSource lifetime = new();
        public void Dispose() => lifetime.Cancel();

        public async Task<bool> Verify(CancellationToken token)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token,token);
            var ct = linked.Token;
            if (Jar.GetCookies(YouTubeBrowser.Home).Count == 0) return false;
            DoubleNegative = false;
            var next = await owner.Check(this, 1, ct);
            if (next == null)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
                catch (OperationCanceledException)
                {
                    owner.Diagnostics.Record(LoginEvent.Cancelled, stage: CheckStage);
                    throw;
                }
                next = await owner.Check(this, 2, ct);
                DoubleNegative = next == null;
            }
            ct.ThrowIfCancellationRequested();
            if (next == null) return false;
            Jar = next;
            var active = Jar.GetCookies(YouTubeBrowser.Home).Cast<Cookie>().ToArray();
            RefreshBy = active.Where(c => c.Expires != DateTime.MinValue)
                .Select(c => c.Expires.ToUniversalTime()).DefaultIfEmpty(DateTime.MaxValue).Min();
            return active.Length > 0;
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
