using VideoDownload.Infrastructure.Extraction;

namespace VideoDownload.Providers.YouTube;

// 一次专用官网登录只交还受限解析能力。站点外的访客解析器无法取得此引用。
public interface IYouTubeSession : IDisposable
{
    Task<bool> Verify(CancellationToken token);
    Task<PlaybackItem> Item(Uri page, CancellationToken token);
    Task<MediaPage> Page(Uri page, int offset, int count, CancellationToken token);
}

public sealed class YouTubeAccount(Func<CancellationToken, Task<IYouTubeSession>> authorize) : IAuthProvider
{
    public string Site => YouTubeSite.SiteId;
    public string Name => "YouTube";
    public string Method => "专用浏览器登录";
    public string? Account => current == null ? null : "已验证账号";
    private readonly object gate = new();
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
            steps.Report(new("请在专用浏览器中完成官网登录，关闭专用窗口后将核对身份。"));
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
                (current, next) = (next, current);
                generation++;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("本次登录已超时，请重试。");
        }
        finally { next?.Dispose(); }
    }

    public async Task<bool> Validate(CancellationToken token)
    {
        var session = current;
        if (session == null) return false;
        var valid = await session.Verify(token);
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (current != session) return current != null;
            if (valid) return true;
            current = null;
        }
        session.Dispose();
        return false;
    }

    public void Logout()
    {
        IYouTubeSession? old;
        lock (gate)
        {
            generation++;
            old = current;
            current = null;
        }
        old?.Dispose();
    }

    internal async Task<T> Request<T>(Func<Task<T>> guest, Func<IYouTubeSession, Task<T>> signed,
        CancellationToken ct)
    {
        var session = current;
        try
        {
            var result = session == null ? await guest() : await signed(session);
            ct.ThrowIfCancellationRequested();
            if (current != session)
                throw new InvalidOperationException("账号已更换，请重新核对所选内容。");
            return result;
        }
        catch (LoginRequired) when (session != null && current == session)
        {
            if (await Validate(ct))
                throw new UnauthorizedAccessException("当前账号无权访问此内容。");
            throw new LoginRequired("身份已过期，请重新登录。", Site);
        }
    }
}
