using System.Net;

namespace VideoDownload.Providers.YouTube;

internal enum LoginEvent
{
    Missing, RestoreFailed, Restored, LocalExpired, LoggedIn, Verified, Rotated,
    Negative, Uncertain, NetworkError, Challenge, Denied, ToolUnverified,
    NoPersistentCookies, SaveFailed, Logout, ConfirmationRequired
}

// 只允许固定事件、时间和汇总计数进入本地诊断。诊断失败不得改变登录结果。
internal sealed class YouTubeLoginDiagnostics(LocalData data)
{
    private readonly string path = data.Location("youtube-login.jsonl");
    private readonly object gate = new();

    internal void Record(LoginEvent reason, CookieContainer? jar = null, int updates = 0)
    {
        var now = DateTime.UtcNow;
        var cookies = jar?.GetCookies(YouTubeBrowser.Home).Cast<Cookie>().ToArray() ?? [];
        var minutes = cookies.Where(c => c.Expires != DateTime.MinValue)
            .Select(c => (int?)Math.Max(0, (c.Expires.ToUniversalTime() - now).TotalMinutes)).ToArray();
        var line = JsonSerializer.Serialize(new
        {
            utc = now, reason = reason.ToString(), count = cookies.Length, persistent = minutes.Length,
            minMinutes = minutes.Min(), maxMinutes = minutes.Max(), updates
        });
        lock (gate)
        {
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length >= 64 * 1024)
                    File.Move(path, path + ".previous", true);
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
