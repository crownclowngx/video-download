using System.Net;
using System.Text.Json.Serialization;
using VideoDownload.Infrastructure.Extraction;

namespace VideoDownload.Providers.YouTube;

internal enum LoginEvent
{
    Missing, RestoreFailed, Restored, LocalExpired, LoggedIn, Verified, Rotated,
    Negative, Uncertain, NetworkError, Challenge, Denied, ToolUnverified,
    NoPersistentCookies, SaveFailed, Logout, ConfirmationRequired,
    RecoveryBound, IdentityUnconfirmed, RecoveryStarted, RecoveryJoined, RecoveryVerified,
    RecoveryDeferred, RecoveryManual, RecoveryCancelled, RecoveryRequestSucceeded, CleanupPending,
    StoreOpened, SnapshotSaved, NegativeConfirmed, VerificationReused, Extracted, Restricted,
    RateLimited, Cancelled, Failed, BrowserReopened, RecoveryDisabled, RecoveryUnbound,
    RecoveryBindingInvalid, RecoveryCooldown, RecoveryIneligible, RecoveryProfileMismatch,
    RefreshStarted, RefreshSaved, RefreshStopped, RefreshCancelled, FirstDownloadRefresh, ChallengeRefresh
}

internal enum LoginOperation { ManualLogin, Validate, Resolve, Inspect, Download, Playlist, ScheduledRefresh }
internal enum LoginStage { Home, Extract, Browser, RecoveryHome }
internal enum RequestIdentity { Guest, Signed }

// 仅在当前实例内编号。并发解析、二次复验和后台恢复沿用发起操作的上下文，不生成身份标识。
internal sealed class YouTubeLoginDiagnostics(LocalData data, YouTubeRecoveryMode mode)
{
    private readonly string path = data.Location("youtube-login.jsonl");
    private readonly object gate = new();
    private readonly AsyncLocal<Operation?> current = new();
    private int sequence;
    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private sealed class Operation(YouTubeLoginDiagnostics owner, Operation? previous, int number, LoginOperation kind) : IDisposable
    {
        internal readonly int Number = number;
        internal readonly LoginOperation Kind = kind;
        public void Dispose() => owner.current.Value = previous;
    }

    internal IDisposable Begin(LoginOperation kind) =>
        current.Value = new Operation(this, current.Value, Interlocked.Increment(ref sequence), kind);

    internal static LoginEvent Failure(Exception error, CancellationToken token, LoginStage stage) => error switch
    {
        OperationCanceledException when token.IsCancellationRequested => LoginEvent.Cancelled,
        ExtractionException { Error: ExtractionError.Challenge } => LoginEvent.Challenge,
        ExtractionException { Error: ExtractionError.RateLimited } or HttpRequestException
            { StatusCode: HttpStatusCode.TooManyRequests } => LoginEvent.RateLimited,
        ExtractionException { Error: ExtractionError.Restricted } or LoginRequired => LoginEvent.Restricted,
        ExtractionException { Error: ExtractionError.Unverified } =>
            stage == LoginStage.Extract ? LoginEvent.ToolUnverified : LoginEvent.IdentityUnconfirmed,
        ExtractionException { Error: ExtractionError.Network or ExtractionError.Timeout }
            or HttpRequestException or OperationCanceledException or TimeoutException => LoginEvent.NetworkError,
        InvalidDataException => LoginEvent.Uncertain,
        _ => LoginEvent.Failed
    };

    internal void Record(LoginEvent reason, CookieContainer? jar = null, CookieChanges? changes = null,
        LoginStage? stage = null, RequestIdentity? identity = null, int? attempt = null,
        HttpStatusCode? status = null, long? started = null)
    {
        try
        {
            var now = DateTime.UtcNow;
            var cookies = jar?.GetCookies(YouTubeBrowser.Home).Cast<Cookie>().ToArray() ?? [];
            var minutes = cookies.Where(c => c.Expires != DateTime.MinValue)
                .Select(c => (int?)Math.Max(0, (c.Expires.ToUniversalTime() - now).TotalMinutes)).ToArray();
            var op = current.Value;
            var line = JsonSerializer.Serialize(new
            {
                utc = now, reason = reason.ToString(), mode = mode.ToString(),
                operation = op?.Kind.ToString(), sequence = op?.Number, stage = stage?.ToString(),
                access = identity?.ToString(), attempt, http = (int?)status,
                elapsedMs = started is long start ? (long?)Stopwatch.GetElapsedTime(start).TotalMilliseconds : null,
                count = jar == null ? null : (int?)cookies.Length, persistent = jar == null ? null : (int?)minutes.Length,
                minMinutes = minutes.Min(), maxMinutes = minutes.Max(), updates = changes?.Accepted,
                added = changes?.Added, valueChanged = changes?.ValueChanged,
                expiryOnly = changes?.ExpiryOnly, removed = changes?.Removed
            }, Options);
            lock (gate)
            {
                if (File.Exists(path) && new FileInfo(path).Length >= 256 * 1024)
                    File.Move(path, path + ".previous", true);
                File.AppendAllText(path, line + Environment.NewLine);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CookieException or JsonException) { }
    }
}
