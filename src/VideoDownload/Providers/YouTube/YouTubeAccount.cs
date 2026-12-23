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

public sealed class YouTubeAccount : IAuthProvider, IDisposable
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
    }

    public string Site => YouTubeSite.SiteId;
    public string Name => "YouTube";
    public string Method => "专用浏览器登录";
    public string? Account => current == null
        ? store?.NeedsConfirmation == true ? "需要官网确认" : null
        : notice ?? (verified ? "已验证账号" : "等待官网复验");
    private readonly object gate = new();
    private readonly SemaphoreSlim verification = new(1, 1);
    private long verifiedAt;
    private volatile IYouTubeSession? current;
    private long generation;

    public async Task Login(IProgress<LoginStep> steps, CancellationToken token)
    {
        long attempt;
        lock (gate) attempt = ++generation;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(6));
        var ct = timeout.Token;
        IYouTubeSession? next = null;
        try
        {
            steps.Report(new("请在专用 Edge 窗口确认 YouTube 账号后关闭窗口。拾流会保留专属浏览器数据，并加密保存本站会话。请勿开启同步或保存密码。在拾流中退出可清除两者。"));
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
                generation++;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("本次登录已超时，请重试。");
        }
        finally { next?.Dispose(); }
    }

    public Task<bool> Validate(CancellationToken token) =>
        current is { } session ? Validate(session, false, token) : Task.FromResult(false);

    // 同一账号串行复验。普通解析短时复用成功结果，明确的权限拒绝始终重新核对。
    private async Task<bool> Validate(IYouTubeSession session, bool allowRecent, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        await verification.WaitAsync(token);
        try
        {
            lock (gate)
            {
                if (current != session) return false;
                if (verified && (verifiedAt >= started || allowRecent &&
                    Stopwatch.GetElapsedTime(verifiedAt) < TimeSpan.FromMinutes(10))
                    && (store == null || store.CanReuse(session))) return true;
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
                    return verified = true;
                }
                store?.Invalidate(session);
                verified = false;
                current = null;
                generation++;
            }
            session.Dispose();
            return false;
        }
        catch (Exception error)
        {
            lock (gate)
                if (current == session)
                {
                    verified = false;
                    if (!token.IsCancellationRequested)
                        notice = error is ExtractionException { Error: ExtractionError.Challenge }
                            ? "需要官网确认" : "暂时无法复验";
                }
            throw;
        }
        finally { verification.Release(); }
    }

    public void Logout() => Release(true);
    public void Dispose() => Release(false);

    private void Release(bool logout)
    {
        IYouTubeSession? old;
        lock (gate)
        {
            generation++;
            verified = false;
            old = current;
            current = null;
        }
        old?.Dispose();
        if (logout) store?.Clear(LoginEvent.Logout);
    }

    internal async Task<T> Request<T>(Func<Task<T>> guest, Func<IYouTubeSession, Task<T>> signed,
        CancellationToken ct)
    {
        var session = current;
        if (session != null && !await Validate(session, true, ct))
        {
            if (current != null) throw new InvalidOperationException("账号已变化，请重新核对。");
            session = null;
        }
        try
        {
            var result = session == null ? await guest() : await signed(session);
            ct.ThrowIfCancellationRequested();
            if (current != session)
                throw new InvalidOperationException("账号已更换，请重新核对所选内容。");
            if (session != null)
                lock (gate)
                    if (current == session && verified) notice = null;
            return result;
        }
        catch (ExtractionException e) when (e.Error is ExtractionError.Challenge or ExtractionError.Unverified)
        {
            if (session != null)
            {
                lock (gate)
                    if (current == session) notice = e.Error == ExtractionError.Challenge
                        ? "需要官网确认" : "解析器未确认身份";
                store?.Diagnostics.Record(e.Error == ExtractionError.Challenge ? LoginEvent.Challenge : LoginEvent.ToolUnverified);
            }
            throw;
        }
        catch (Exception e) when (e is LoginRequired or ExtractionException { Error: ExtractionError.Restricted })
        {
            ct.ThrowIfCancellationRequested();
            if (current != session) throw new InvalidOperationException("账号已变化，请重新核对。");
            if (session == null) throw new LoginRequired("请登录有权访问此内容的 YouTube 账号。", Site);
            if (await Validate(session, false, ct))
            {
                store?.Diagnostics.Record(LoginEvent.Denied);
                throw new YouTubeDenied();
            }
            if (current != null) throw new InvalidOperationException("账号已变化，请重新核对。");
            // 过期后只在原站点重新确认访客可用性，公开内容不因账号过期而阻塞。
            try
            {
                var result = await guest();
                ct.ThrowIfCancellationRequested();
                if (current != null) throw new InvalidOperationException("账号已变化，请重新核对。");
                return result;
            }
            catch (ExtractionException error) when (error.Error == ExtractionError.Restricted)
            {
                throw new LoginRequired("请重新登录有权访问此内容的 YouTube 账号。", Site);
            }
        }
    }
}
