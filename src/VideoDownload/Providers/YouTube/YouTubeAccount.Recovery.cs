using VideoDownload.Infrastructure.Extraction;

namespace VideoDownload.Providers.YouTube;

public sealed partial class YouTubeAccount
{
    // 由 gate 保护。启动复验只负责隔离，只有实际业务请求才会创建本轮。
    private sealed class Attempt
    {
        internal readonly CancellationTokenSource Stop = new(TimeSpan.FromSeconds(30));
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Waiters;
    }

    private Attempt? recovering;
    private bool manualLogin;

    private Task? StopRecovery()
    {
        if (recovering is not { } active) return null;
        active.Stop.Cancel();
        return IgnoreFailure(active.Finished.Task);

        static async Task IgnoreFailure(Task task) =>
            await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task<IYouTubeSession?> RecoverForRequest(long version, LoginOperation kind, CancellationToken ct)
    {
        Attempt active;
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if (version != generation || manualLogin)
                throw new InvalidOperationException("账号已变化，请重新核对。");
            if (current != null || store == null) return current;
            if (recovering != null)
            {
                active = recovering;
                store.Diagnostics.Record(LoginEvent.RecoveryJoined);
            }
            else
            {
                var reserved = store.Reserve(kind);
                if (reserved == null) return null;
                active = recovering = new Attempt();
                _ = Task.Run(() => RunRecovery(active, version, reserved));
            }
            active.Waiters++;
        }
        try
        {
            await active.Finished.Task.WaitAsync(ct);
            lock (gate)
            {
                if (generation != version || current == null) throw YouTubeLogin.ManualConfirmation();
                return current;
            }
        }
        finally
        {
            Task? cleanup = null;
            lock (gate)
                if (--active.Waiters == 0 && recovering == active && !active.Finished.Task.IsCompleted)
                    cleanup = StopRecovery();
            if (cleanup != null) await cleanup;
        }
    }

    private async Task RunRecovery(Attempt active, long version, RecoveryBinding reserved)
    {
        var ct = active.Stop.Token;
        IYouTubeSession? candidate = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            candidate = await store!.Candidate(reserved, ct);
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                CheckRequest(version, null);
                store.CommitRecovery(reserved, candidate);
                current = candidate;
                candidate = null;
                firstDownloadPending = false;
                verified = true;
                verifiedAt = Stopwatch.GetTimestamp();
                notice = null;
                active.Finished.TrySetResult();
            }
        }
        catch (Exception error)
        {
            lock (gate)
            {
                var cancelled = generation != version || active.Waiters == 0;
                var limited = error is ExtractionException { Error: ExtractionError.RateLimited }
                    or HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests };
                var transient = limited || error is IOException or OperationCanceledException or TimeoutException
                    or HttpRequestException { StatusCode: null or >= System.Net.HttpStatusCode.InternalServerError };
                try
                {
                    if (generation == version) store!.EndRecovery(reserved, transient);
                    if (cancelled) store!.Diagnostics.Record(LoginEvent.RecoveryCancelled);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException
                    or System.Security.Cryptography.CryptographicException)
                {
                    // 预先登记的 Reserved 保持关闭。
                    transient = false;
                    store!.Diagnostics.Record(LoginEvent.SaveFailed);
                }
                if (cancelled) active.Finished.TrySetCanceled();
                else active.Finished.TrySetException(limited ? new ExtractionException(ExtractionError.RateLimited)
                    : transient ? YouTubeLogin.Deferred() : YouTubeLogin.ManualConfirmation());
            }
        }
        finally
        {
            candidate?.Dispose();
            lock (gate)
            {
                recovering = null;
                active.Stop.Dispose();
                try { store!.FinishLogout(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    store!.Diagnostics.Record(LoginEvent.CleanupPending);
                }
            }
        }
    }
}
