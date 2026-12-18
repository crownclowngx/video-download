using System.Net;
using Microsoft.Playwright;

namespace VideoDownload.Providers.YouTube;

/// <summary>仅为本次用户发起的登录创建全新临时浏览环境。没有接收现有浏览器路径或用户配置的入口。</summary>
internal sealed class YouTubeBrowser(LocalData data)
{
    internal static readonly Uri Home = new("https://www.youtube.com/");
    internal static bool Allowed(string name) => name is "SID" or "HSID" or "SSID" or "APISID" or "SAPISID"
        or "SIDCC" or "LOGIN_INFO" or "__Secure-1PSID" or "__Secure-3PSID"
        or "__Secure-1PAPISID" or "__Secure-3PAPISID" or "__Secure-1PSIDTS" or "__Secure-3PSIDTS"
        or "__Secure-1PSIDCC" or "__Secure-3PSIDCC";
    private readonly string root = data.Location("youtube-login");

    private static string Edge()
    {
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
        {
            var path = Path.Combine(Environment.GetFolderPath(folder), @"Microsoft\Edge\Application\msedge.exe");
            if (Path.IsPathFullyQualified(path) && File.Exists(path)) return path;
        }
        throw new InvalidOperationException("请先安装 Microsoft Edge 再登录 YouTube。");
    }

    private static bool Linked(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    // 仅回收本应用在此目录创建、且不再有登录操作占用的临时环境。
    internal void Recover()
    {
        if (!Directory.Exists(root) || Linked(root)) return;
        foreach (var marker in Directory.EnumerateFiles(root, "*.pending"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(marker), "N", out _))
                Remove(marker);
    }

    private static bool Remove(string marker)
    {
        try
        {
            using var guard = new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            string profile = Path.ChangeExtension(marker, null);
            if (Directory.Exists(profile))
            {
                if (Linked(profile)) return false;
                Directory.Delete(profile, true);
            }
            guard.Close();
            File.Delete(marker);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal async Task<CookieContainer> Open(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("YouTube 专用窗口当前需要 Windows。");
        var edge = Edge();
        Directory.CreateDirectory(root);
        if (Linked(root)) throw new InvalidOperationException("专用浏览器目录不允许链接。");
        Recover();
        var profile = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var marker = profile + ".pending";
        using var lease = new FileStream(marker, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(profile)) throw new InvalidOperationException("无法创建新的登录环境。");
            Directory.CreateDirectory(profile);
            // 交互期间只运行独立的官方浏览器，无调试端口、脚本或自动填写。
            var start = new ProcessStartInfo(edge)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = {
                    "--user-data-dir=" + profile, "--no-first-run", "--no-default-browser-check",
                    "--disable-background-mode", "--disable-sync", "--disable-extensions",
                    "--app=" + Home.AbsoluteUri
                }
            };
            using (var process = Process.Start(start) ?? throw new InvalidOperationException("无法打开专用浏览器。"))
            {
                // 浏览器诊断可能包含访问上下文，仅排空，不进入应用日志。
                _ = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
                try { await process.WaitForExitAsync(ct); }
                catch (OperationCanceledException)
                {
                    if (!process.HasExited)
                    {
                        process.CloseMainWindow();
                        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
                        catch (TimeoutException) { if (!process.HasExited) process.Kill(true); }
                    }
                    throw;
                }
            }
            ct.ThrowIfCancellationRequested();
            // 官网窗口完全关闭后仅在离线环境复用本次临时上下文，只请求本站根路径适用的数据。
            using var driver = await Playwright.CreateAsync();
            await using var context = await driver.Chromium.LaunchPersistentContextAsync(profile, new()
            {
                ExecutablePath = edge, Headless = true, Offline = true, Timeout = 20000,
                ChromiumSandbox = true, ServiceWorkers = ServiceWorkerPolicy.Block
            });
            ct.ThrowIfCancellationRequested();
            var allowed = await context.CookiesAsync([Home.AbsoluteUri]);
            var jar = new CookieContainer(128, 128, 8192);
            foreach (var c in allowed)
            {
                if (c.Domain is not (".youtube.com" or "www.youtube.com" or ".www.youtube.com")
                    || c.Path != "/" || !Allowed(c.Name))
                    continue;
                var cookie = new System.Net.Cookie(c.Name, c.Value, "/", Home.Host) { Secure = true, HttpOnly = c.HttpOnly };
                if (c.Expires > 0) cookie.Expires = DateTimeOffset.FromUnixTimeSeconds((long)c.Expires).UtcDateTime;
                if (!cookie.Expired) jar.Add(cookie);
            }
            return jar;
        }
        catch (Exception e) when (e is PlaywrightException or CookieException or System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException("专用登录环境无法完成交接，请关闭窗口后重试。");
        }
        finally
        {
            lease.Close();
            for (int i = 0; i < 5 && !Remove(marker); i++)
                await Task.Delay(150);
        }
    }
}
