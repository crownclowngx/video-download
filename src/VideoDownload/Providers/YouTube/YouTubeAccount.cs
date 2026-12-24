using VideoDownload.Infrastructure.Extraction;

namespace VideoDownload.Providers.YouTube;

// 一次专用官网登录只交还受限解析能力。站点外的访客解析器无法取得此引用。
public interface IYouTubeSession : IDisposable
{
    Task<bool> Verify(CancellationToken token);
    Task<PlaybackItem> Item(Uri page, CancellationToken token);
    Task<MediaPage> Page(Uri page, int offset, int count, CancellationToken token);
}

internal sealed class YouTubeDenied() : Exception("当前账号无权访问此内容，请确认授权范围或更换账号。");

public sealed partial class YouTubeAccount : IAuthProvider, IDisposable
{
    private readonly Func<CancellationToken, Task<IYouTubeSession>> authorize;
    private readonly YouTubeLogin? store;
    private volatile bool verified;
    private volatile string? notice;

    public YouTubeAccount(Func<CancellationToken, Task<IYouTubeSession>> authorize) => this.authorize = authorize;
    public YouTubeAccount(YouTubeLogin login) : this(login.Open)
    {
        store = login;
        current = login.Restore();
        firstDownloadPending = current != null && login.RefreshDue(current) != null;
    }

    public string Site => YouTubeSite.SiteId;
    public string Name => "YouTube";
    public string Method => "专用浏览器登录";
    public string? Account => current is not { } session
        ? store?.NeedsConfirmation == true ? "需要官网确认" : null
        : notice ?? (verified ? store?.RefreshStatus(session, firstDownloadPending) ?? "已验证账号" : "等待官网复验");
    private readonly object gate = new();
    private readonly SemaphoreSlim verification = new(1, 1);
    private long verifiedAt;
    private volatile IYouTubeSession? current;
    private long generation;

    public async Task Login(IProgress<LoginStep> steps, CancellationToken token)
    {
        using var operation = store?.Diagnostics.Begin(LoginOperation.ManualLogin);
        long attempt;
        Task? previous;
        lock (gate)
        {
            attempt = ++generation;
            manualLogin = true;
            previous = CancelRefresh() ?? StopRecovery();
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(6));
        var ct = timeout.Token;
        IYouTubeSession? next = null;
        try
        {
            if (previous != null) await previous.WaitAsync(ct);
            lock (gate)
                if (generation != attempt) throw new InvalidOperationException("登录请求已失效。");
            steps.Report(new("请在专用 Edge 窗口确认 YouTube 账号后关闭窗口。拾流会保留专属浏览器数据，并加密保存本站会话。请勿开启同步或保存密码。在拾流中退出可清除两者。" + store?.RecoveryNotice));
            next = await authorize(ct);
            ct.ThrowIfCancellationRequested();
            steps.Report(new("正在复验官网身份…"));
            if (!await next.Verify(ct))
                throw new InvalidOperationException("官网未确认登录，请重试。");
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                if (generation != attempt)
                    throw new InvalidOperationException("登录请求已失效。");
                store?.Save(next);
                store?.LoggedIn(next);
                (current, next) = (next, current);
                notice = null;
                verifiedAt = Stopwatch.GetTimestamp();
                verified = true;
                manualLogin = false;
                firstDownloadPending = false;
                generation++;
                ScheduleRefresh();
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("本次登录已超时，请重试。");
        }
        finally
        {
            lock (gate) if (generation == attempt)
            {
                manualLogin = false;
                ScheduleRefresh();
            }
            next?.Dispose();
        }
    }

    public async Task<bool> Validate(CancellationToken token)
    {
        using var operation = store?.Diagnostics.Begin(LoginOperation.Validate);
        return current is { } session && await Validate(session, false, token);
    }

    // 同一账号串行复验。普通解析短时复用成功结果，明确的权限拒绝始终重新核对。
    private async Task<bool> Validate(IYouTubeSession session, bool allowRecent, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        bool expired = false;
        await verification.WaitAsync(token);
        try
        {
            lock (gate)
            {
                if (current != session) return false;
                if (verified && (verifiedAt >= started || allowRecent &&
                    Stopwatch.GetElapsedTime(verifiedAt) < TimeSpan.FromMinutes(10))
                    && (store == null || store.CanReuse(session)))
                {
                    store?.Diagnostics.Record(LoginEvent.VerificationReused);
                    return true;
                }
            }
            var valid = await session.Verify(token);
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (current != session) return false;
                if (valid)
                {
                    store?.Save(session);
                    notice = null;
                    verifiedAt = Stopwatch.GetTimestamp();
                    verified = true;
                    ScheduleRefresh();
                    return true;
                }
                CancelRefresh();
                verified = false;
                current = null;
                expired = true;
                store?.Invalidate(session);
            }
            return false;
        }
        catch (Exception error)
        {
            lock (gate)
                if (current == session)
                {
                    verified = false;
                    if (error is ExtractionException { Error: ExtractionError.Challenge or ExtractionError.Unverified
                        or ExtractionError.RateLimited } or HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests })
                        BlockRefresh(session);
                    if (!token.IsCancellationRequested)
                        notice = error is ExtractionException { Error: ExtractionError.Challenge or ExtractionError.Unverified }
                            ? "需要官网确认" : "暂时无法复验";
                }
            throw;
        }
        finally
        {
            verification.Release();
            if (expired) session.Dispose();
        }
    }

    public void Logout() => Release(true);
    public void Dispose() => Release(false);

    private void Release(bool logout)
    {
        IYouTubeSession? old = null;
        try
        {
            lock (gate)
            {
                generation++;
                manualLogin = false;
                StopRecovery();
                CancelRefresh();
                verified = false;
                old = current;
                current = null;
                if (logout) store?.Clear(LoginEvent.Logout, recovering != null || refreshing != null);
            }
        }
        finally { old?.Dispose(); }
    }

    internal async Task<T> Request<T>(LoginOperation kind, Func<Task<T>> guest, Func<IYouTubeSession, Task<T>> signed,
        CancellationToken ct)
    {
        using var operation = store?.Diagnostics.Begin(kind);
        long version;
        IYouTubeSession? session;
        lock (gate) (version, session) = (generation, current);
        bool refreshed = false;
        if (session == null || !await Validate(session, true, ct))
        {
            session = await RecoverForRequest(version, kind, ct);
            refreshed = session != null;
        }
        else if (kind == LoginOperation.Download)
            refreshed = await RefreshForDownload(session, version, null, ct);
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            long before;
            lock (gate)
            {
                CheckRequest(version, session);
                before = refreshNumber;
            }
            try
            {
                var result = await Extract(session, attempt + 1);
                ct.ThrowIfCancellationRequested();
                lock (gate)
                {
                    CheckRequest(version, session);
                    if (session != null && verified)
                    {
                        store?.RequestSucceeded(session);
                        ScheduleRefresh();
                        notice = null;
                    }
                }
                return result;
            }
            catch (ExtractionException e) when (e.Error is ExtractionError.Challenge or ExtractionError.Unverified
                or ExtractionError.RateLimited)
            {
                if (session != null)
                {
                    if (kind == LoginOperation.Download && e.Error == ExtractionError.Challenge &&
                        attempt == 0 && !refreshed && await RefreshForDownload(session, version, before, ct))
                    {
                        refreshed = true;
                        continue;
                    }
                    lock (gate)
                        if (current == session)
                        {
                            BlockRefresh(session);
                            if (e.Error != ExtractionError.RateLimited) notice = e.Error == ExtractionError.Challenge
                                ? "需要官网确认" : "解析器未确认身份";
                        }
                }
                throw;
            }
            catch (Exception e) when (e is LoginRequired or ExtractionException { Error: ExtractionError.Restricted })
            {
                ct.ThrowIfCancellationRequested();
                lock (gate) CheckRequest(version, session);
                if (session == null) throw new LoginRequired("请登录有权访问此内容的 YouTube 账号。", Site);
                if (await Validate(session, false, ct))
                {
                    store?.Diagnostics.Record(LoginEvent.Denied);
                    throw new YouTubeDenied();
                }
                if (attempt != 0 || refreshed) throw YouTubeLogin.ManualConfirmation();
                // 只允许一次原站只读重放。未绑定恢复的普通过期仍可重新检查公开资源。
                session = await RecoverForRequest(version, kind, ct);
            }
        }

        // 仅观测解析调用。后续权限复验、账号变化或持久化失败不能归到解析器名下。
        async Task<T> Extract(IYouTubeSession? active, int attempt)
        {
            var started = Stopwatch.GetTimestamp();
            var identity = active == null ? RequestIdentity.Guest : RequestIdentity.Signed;
            void Report(LoginEvent reason) => store?.Diagnostics.Record(reason, stage: LoginStage.Extract,
                identity: identity, attempt: attempt, started: started);
            try
            {
                var result = active == null ? await guest() : await signed(active);
                Report(LoginEvent.Extracted);
                return result;
            }
            catch (Exception error)
            {
                Report(YouTubeLoginDiagnostics.Failure(error, ct, LoginStage.Extract));
                throw;
            }
        }
    }

    private void CheckRequest(long version, IYouTubeSession? session)
    {
        if (generation != version || current != session)
            throw new InvalidOperationException("账号已变化，请重新核对。");
    }
}
