using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using VideoDownload.Infrastructure.Extraction;

namespace VideoDownload.Providers.YouTube;

// 仅在试验模式使用。完全匹配官网配置中的账号和委托上下文，不能只比较登录布尔值。
// DATASYNC_ID 是候选连续性信号，不是 Google 的正式身份协议。缺失或歧义时不能建立自动恢复绑定。
internal static class YouTubeIdentity
{
    internal static string? Read(string html)
    {
        ReadOnlySpan<byte> prefix = "ytcfg.set("u8;
        ReadOnlySpan<byte> input = Encoding.UTF8.GetBytes(html);
        string? identity = null;
        int i;
        while ((i = input.IndexOf(prefix)) >= 0)
        {
            input = input[(i + prefix.Length)..];
            while (!input.IsEmpty && input[0] is 9 or 10 or 13 or 32) input = input[1..];
            if (!input.StartsWith("{"u8)) continue;
            try
            {
                var reader = new Utf8JsonReader(input);
                using var config = JsonDocument.ParseValue(ref reader);
                input = input[(int)reader.BytesConsumed..];
                var root = config.RootElement;
                if (!root.TryGetProperty("DATASYNC_ID", out var value)) continue;
                if (!root.TryGetProperty("LOGGED_IN", out var login) || login.ValueKind != JsonValueKind.True
                    || value.ValueKind != JsonValueKind.String
                    || root.EnumerateObject().Count(p => p.NameEquals("DATASYNC_ID")) != 1)
                    return null;
                var id = value.GetString()!;
                if (!Regex.IsMatch(id, @"\A[0-9]{10,30}\|\|(?:[0-9]{10,30})?\z", RegexOptions.NonBacktracking)
                    || identity != null && id != identity) return null;
                identity = id;
            }
            catch (JsonException) { return null; }
        }
        return identity;
    }
}

internal enum RecoveryState { Active, Eligible, Reserved, AwaitingRequest, Deferred, Manual }

// 独立于凭据的 DPAPI 授权记录。只关联同一份密文，单有一个专用目录或隔离文件不能启动 Edge。
internal sealed record RecoveryBinding(Guid Profile, YouTubeRecoveryMode Mode, string Identity,
    string Snapshot, RecoveryState State, DateTime RetryAfter = default, DateTimeOffset RefreshAt = default)
{
    internal bool Matches(byte[] snapshot) => Snapshot == Convert.ToHexString(SHA256.HashData(snapshot));
}

internal sealed class YouTubeRecovery(LocalData data, YouTubeRecoveryMode mode)
{
    private readonly string path = data.Location("youtube.recovery");
    private static byte[] Purpose => "Shiliu/YouTube/recovery"u8.ToArray();
    internal bool Enabled => mode is YouTubeRecoveryMode.Offline or YouTubeRecoveryMode.Online or YouTubeRecoveryMode.Scheduled;
    internal bool Exists => Enabled && File.Exists(path);

    internal RecoveryBinding? Read(byte[] snapshot)
    {
        if (!OperatingSystem.IsWindows() || !Enabled || !File.Exists(path)) return null;
        try
        {
            var raw = ProtectedData.Unprotect(File.ReadAllBytes(path), Purpose, DataProtectionScope.CurrentUser);
            try
            {
                var binding = JsonSerializer.Deserialize<RecoveryBinding>(raw);
                return binding != null && binding.Mode == mode && binding.Profile != Guid.Empty
                    && !string.IsNullOrEmpty(binding.Identity) && binding.Matches(snapshot) ? binding : null;
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            return null;
        }
    }

    internal void Write(RecoveryBinding? binding)
    {
        if (binding == null)
        {
            File.Delete(path);
            File.Delete(path + ".new");
            return;
        }
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var raw = JsonSerializer.SerializeToUtf8Bytes(binding);
        try { LocalData.Atomic(path, ProtectedData.Protect(raw, Purpose, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }
}

public sealed partial class YouTubeLogin
{
    internal string RecoveryNotice => recovery switch
    {
        YouTubeRecoveryMode.Offline => "已启用离线恢复试验。后续可在需要时重新读取此专用环境并向官网复验。",
        YouTubeRecoveryMode.Online => "已启用联网恢复试验。后续可在需要时后台重开此专用环境访问 YouTube 并复验。",
        YouTubeRecoveryMode.Scheduled => "已启用定时刷新试验。绑定后每 110 分钟、重启后首次下载或下载解析要求验证时，拾流会在后台短暂重开专用 Edge 复验原账号。退出账号可停止。",
        _ => ""
    };

    internal static SitePauseRequired ManualConfirmation() =>
        new("无法确认原 YouTube 账号。请从设置打开专用浏览器确认后继续。", true);

    private RecoveryBinding? Pending() =>
        bindings.Enabled && !File.Exists(file) && File.Exists(Suspended)
            ? bindings.Read(File.ReadAllBytes(Suspended)) : null;

    // 在打开 Edge 前消耗一次资格，进程中断或写盘异常时不重复启动。
    internal RecoveryBinding? Reserve(LoginOperation kind)
    {
        // 定时模式的隔离快照只在真正下载时允许恢复。启动、浏览和预检不启动 Edge。
        if (recovery == YouTubeRecoveryMode.Scheduled && File.Exists(Suspended)
            && (kind != LoginOperation.Download || !bindings.Exists))
        {
            throw ManualConfirmation();
        }
        if (!bindings.Enabled || File.Exists(LogoutPending))
        {
            if (!bindings.Enabled && File.Exists(Suspended)) Diagnostics.Record(LoginEvent.RecoveryDisabled);
            return null;
        }
        var binding = Pending();
        if (binding == null)
        {
            if (File.Exists(Suspended))
            {
                if (bindings.Exists)
                {
                    Diagnostics.Record(LoginEvent.RecoveryBindingInvalid);
                    throw ManualConfirmation();
                }
                Diagnostics.Record(LoginEvent.RecoveryUnbound);
            }
            return null;
        }
        if (binding.State == RecoveryState.Deferred && binding.RetryAfter > DateTime.UtcNow)
        {
            Diagnostics.Record(LoginEvent.RecoveryCooldown);
            throw Deferred();
        }
        if (binding.State is not (RecoveryState.Eligible or RecoveryState.Deferred))
        {
            Diagnostics.Record(LoginEvent.RecoveryIneligible);
            throw ManualConfirmation();
        }
        if (edge.Profile != binding.Profile)
        {
            Diagnostics.Record(LoginEvent.RecoveryProfileMismatch);
            throw ManualConfirmation();
        }
        var reserved = binding with { State = RecoveryState.Reserved };
        bindings.Write(reserved);
        Diagnostics.Record(LoginEvent.RecoveryStarted);
        return reserved;
    }

    internal static SitePauseRequired Deferred() =>
        new("YouTube 专用环境暂时无法复验。请稍后继续，或在设置中手动确认账号。", true);

    internal async Task<IYouTubeSession> Candidate(RecoveryBinding reserved, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        System.Net.CookieContainer cookies;
        string? identity;
        try
        {
            (cookies, identity) = await edge.Reopen(reserved.Profile, reserved.Mode, ct);
            Diagnostics.Record(LoginEvent.BrowserReopened, cookies, stage: LoginStage.Browser, started: started);
        }
        catch (Exception e)
        {
            Diagnostics.Record(YouTubeLoginDiagnostics.Failure(e, ct, LoginStage.Browser),
                stage: LoginStage.Browser, started: started);
            throw;
        }
        ct.ThrowIfCancellationRequested();
        if (reserved.Mode != YouTubeRecoveryMode.Offline && identity != reserved.Identity)
        {
            Diagnostics.Record(LoginEvent.IdentityUnconfirmed, stage: LoginStage.Browser);
            throw ManualConfirmation();
        }
        var session = new Session(cookies, channel, this)
        {
            Binding = reserved with { State = RecoveryState.AwaitingRequest }
        };
        try
        {
            if (!await session.Verify(ct)) throw ManualConfirmation();
            return session;
        }
        catch { session.Dispose(); throw; }
    }

    internal void CommitRecovery(RecoveryBinding reserved, IYouTubeSession session)
    {
        if (Pending() != reserved || edge.Profile != reserved.Profile) throw ManualConfirmation();
        if (reserved.Mode == YouTubeRecoveryMode.Scheduled)
            ((Session)session).Binding = reserved with { State = RecoveryState.AwaitingRequest, RefreshAt = NextRefresh };
        Save(session);
        Diagnostics.Record(LoginEvent.RecoveryVerified);
    }

    internal void EndRecovery(RecoveryBinding reserved, bool transient)
    {
        if (Pending() != reserved) return;
        bindings.Write(reserved with
        {
            State = transient ? RecoveryState.Deferred : RecoveryState.Manual,
            RetryAfter = transient ? DateTime.UtcNow.AddMinutes(15) : default
        });
        Diagnostics.Record(transient ? LoginEvent.RecoveryDeferred : LoginEvent.RecoveryManual);
    }

    internal void RequestSucceeded(IYouTubeSession session)
    {
        var active = (Session)session;
        if (active.Binding is not { State: RecoveryState.AwaitingRequest } binding) return;
        var ready = binding with { State = RecoveryState.Active };
        if (!File.Exists(file) || bindings.Read(File.ReadAllBytes(file)) != binding) return;
        bindings.Write(ready);
        active.Binding = ready;
        Diagnostics.Record(LoginEvent.RecoveryRequestSucceeded);
    }
}
