using System.Security.Cryptography;

namespace VideoDownload.Providers.YouTube;

public sealed partial class YouTubeLogin
{
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(110);
    private DateTimeOffset NextRefresh => Clock.GetUtcNow() + RefreshInterval;

    internal string? RefreshStatus(IYouTubeSession session, bool pending) =>
        recovery != YouTubeRecoveryMode.Scheduled ? null :
        RefreshDue(session) == null ? "已验证 · 定时刷新未开启" :
        pending ? "已验证 · 首次下载时刷新" : "已验证 · 定时刷新已开启";

    internal DateTimeOffset? RefreshDue(IYouTubeSession session) =>
        ((Session)session).Binding is { Mode: YouTubeRecoveryMode.Scheduled, State: RecoveryState.Active } binding
            && binding.RefreshAt != default ? binding.RefreshAt : null;

    private bool IsCurrent(RecoveryBinding binding) =>
        !File.Exists(LogoutPending) && File.Exists(file) && bindings.Read(File.ReadAllBytes(file)) == binding;

    // 打开浏览器前先消耗本轮资格。中途退出或复验失败时，保留原快照供普通请求使用。
    internal RecoveryBinding StopSchedule(IYouTubeSession session)
    {
        var active = (Session)session;
        if (active.Binding is not { Mode: YouTubeRecoveryMode.Scheduled, State: RecoveryState.Active } original)
            throw ManualConfirmation();
        var stopped = original with { State = RecoveryState.Manual };
        active.Binding = stopped;
        if (!IsCurrent(original)) throw ManualConfirmation();
        bindings.Write(stopped);
        return stopped;
    }

    internal RecoveryBinding BeginRefresh(IYouTubeSession session)
    {
        var stopped = StopSchedule(session);
        if (edge.Profile != stopped.Profile)
        {
            Diagnostics.Record(LoginEvent.RecoveryProfileMismatch);
            throw ManualConfirmation();
        }
        Diagnostics.Record(LoginEvent.RefreshStarted);
        return stopped;
    }

    internal void CommitRefresh(IYouTubeSession session, RecoveryBinding stopped, IYouTubeSession candidate)
    {
        if (!IsCurrent(stopped) || edge.Profile != stopped.Profile) throw ManualConfirmation();
        var next = (Session)candidate;
        next.Binding = stopped with { State = RecoveryState.Active, RefreshAt = NextRefresh };
        Save(next);
        ((Session)session).Adopt(next);
        Diagnostics.Record(LoginEvent.RefreshSaved);
    }
}

public sealed partial class YouTubeAccount
{
    // gate 保护计时器和当前一轮。官网普通复验与 Cookie 轮换均不推迟采集时间。
    private ITimer? refreshTimer;
    private CancellationTokenSource? refreshing;
    private Task<bool>? refreshTask;
    private volatile bool firstDownloadPending;
    private long refreshNumber;

    private void ScheduleRefresh()
    {
        if (firstDownloadPending || manualLogin || current == null || !verified || refreshTimer != null || refreshing != null ||
            store?.RefreshDue(current) is not { } due) return;
        var delay = due - store.Clock.GetUtcNow();
        if (delay <= TimeSpan.Zero) delay = TimeSpan.FromMinutes(1);
        if (delay > YouTubeLogin.RefreshInterval) delay = YouTubeLogin.RefreshInterval;
        var version = generation;
        var session = current;
        ITimer? timer = null;
        timer = store.Clock.CreateTimer(_ =>
        {
            lock (gate)
            {
                if (timer != refreshTimer || generation != version || current != session || manualLogin) return;
                StartRefresh(session, version, true, CancellationToken.None);
            }
        }, null, delay, Timeout.InfiniteTimeSpan);
        refreshTimer = timer;
    }

    // 定时和取址使用同一个交接通道。下载取址已由 YouTubeSite 串行化。
    private Task<bool> StartRefresh(IYouTubeSession session, long version, bool timed, CancellationToken ct)
    {
        refreshTimer?.Dispose();
        refreshTimer = null;
        var stop = refreshing = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(TimeSpan.FromSeconds(30));
        return refreshTask = Task.Run(() => Refresh(session, version, timed, stop.Token));
    }

    // before 为空时只处理重启后首次下载。解析期间若定时刷新已完成，复用该结果。
    private async Task<bool> RefreshForDownload(IYouTubeSession session, long version, long? before,
        CancellationToken ct)
    {
        Task<bool> task;
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            CheckRequest(version, session);
            if (manualLogin || store == null || before == null && !firstDownloadPending) return false;
            if (before != null && refreshNumber != before) return true;
            if (refreshTask != null) task = refreshTask;
            else
            {
                if (store.RefreshDue(session) == null) return false;
                store.Diagnostics.Record(before == null ? LoginEvent.FirstDownloadRefresh : LoginEvent.ChallengeRefresh);
                task = StartRefresh(session, version, false, ct);
            }
        }
        var success = await task.WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (!success) throw YouTubeLogin.ManualConfirmation();
        return true;
    }

    private Task? CancelRefresh()
    {
        refreshTimer?.Dispose();
        refreshTimer = null;
        refreshing?.Cancel();
        return refreshTask;
    }

    private void BlockRefresh(IYouTubeSession session)
    {
        CancelRefresh();
        if (store?.RefreshDue(session) == null) return;
        try { store.StopSchedule(session); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or SitePauseRequired)
        {
            store.Diagnostics.Record(LoginEvent.SaveFailed);
        }
        store.Diagnostics.Record(LoginEvent.RefreshStopped);
    }

    private async Task<bool> Refresh(IYouTubeSession session, long version, bool timed, CancellationToken ct)
    {
        var login = store!;
        using var operation = timed ? login.Diagnostics.Begin(LoginOperation.ScheduledRefresh) : null;
        var acquired = false;
        try
        {
            await verification.WaitAsync(ct);
            acquired = true;
            RecoveryBinding stopped;
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                CheckRequest(version, session);
                if (!verified || login.RefreshDue(session) == null) return false;
                stopped = login.BeginRefresh(session);
            }
            using var next = await login.Candidate(stopped, ct);
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                CheckRequest(version, session);
                login.CommitRefresh(session, stopped, next);
                firstDownloadPending = false;
                refreshNumber++;
                verifiedAt = Stopwatch.GetTimestamp();
                notice = null;
                return true;
            }
        }
        catch (Exception error)
        {
            lock (gate)
            {
                if (!ct.IsCancellationRequested && generation == version && current == session)
                    notice = "定时刷新已停止，请确认官网账号";
                if (error is CryptographicException or UnauthorizedAccessException)
                    login.Diagnostics.Record(LoginEvent.SaveFailed);
                login.Diagnostics.Record(ct.IsCancellationRequested ? LoginEvent.RefreshCancelled : LoginEvent.RefreshStopped);
                return false;
            }
        }
        finally
        {
            lock (gate)
            {
                refreshing!.Dispose();
                refreshing = null;
                refreshTask = null;
                try { login.FinishLogout(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    login.Diagnostics.Record(LoginEvent.CleanupPending);
                }
                if (generation == version && current == session) ScheduleRefresh();
            }
            if (acquired) verification.Release();
        }
    }
}
