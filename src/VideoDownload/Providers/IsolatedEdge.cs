using System.Net;
using Microsoft.Playwright;

namespace VideoDownload.Providers;

/// <summary>仅使用应用创建并标记的专属环境。默认在登录结束时删除，复用须由站点显式启用。</summary>
internal sealed class IsolatedEdge(LocalData data, string folder, Uri start, Uri home,
    Func<string, string, bool> accepts, bool retain = false)
{
    private readonly string root = data.Location(folder);

    private static string Edge()
    {
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
        {
            var path = Path.Combine(Environment.GetFolderPath(folder), @"Microsoft\Edge\Application\msedge.exe");
            if (Path.IsPathFullyQualified(path) && File.Exists(path)) return path;
        }
        throw new InvalidOperationException("请先安装 Microsoft Edge 再登录。");
    }

    private static bool Linked(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private IEnumerable<string> Profiles() => !retain || !Directory.Exists(root) || Linked(root)
        ? [] : Directory.EnumerateFiles(root, "*.retained")
            .Where(p => Guid.TryParseExact(Path.GetFileNameWithoutExtension(p), "N", out _) && !Linked(p));

    // 恢复只能使用已有的、唯一的应用专用目录。调用方不得提供浏览器路径。
    internal Guid? RetainedProfile
    {
        get
        {
            if (Profiles().Take(2).ToArray() is not [var marker]) return null;
            var profile = Path.ChangeExtension(marker, null);
            return Directory.Exists(profile) && !Linked(profile)
                ? Guid.ParseExact(Path.GetFileNameWithoutExtension(marker), "N") : null;
        }
    }

    internal async Task<CookieContainer> Reopen(Guid id, Func<IBrowserContext, CancellationToken, Task>? visit,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (RetainedProfile != id) throw new InvalidOperationException("专用浏览器环境已变化。");
        using var guard = new FileStream(Path.Combine(root, "profile.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        var profile = Path.Combine(root, id.ToString("N"));
        using var lease = new FileStream(profile + ".retained", FileMode.Open, FileAccess.Read, FileShare.None);
        if (RetainedProfile != id) throw new InvalidOperationException("专用浏览器环境已变化。");
        try { return await ReadProfile(Edge(), profile, visit, ct); }
        catch (Exception e) when (e is PlaywrightException or CookieException or System.ComponentModel.Win32Exception)
        {
            throw new IOException("专用浏览器暂时无法交接。");
        }
    }

    public void Forget()
    {
        if (!retain || !Directory.Exists(root)) return;
        if (Linked(root)) throw new IOException("专用浏览器目录不允许链接。");
        using var guard = new FileStream(Path.Combine(root, "profile.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        foreach (var marker in Profiles().ToArray())
        {
            var pending = Path.ChangeExtension(marker, ".pending");
            File.Move(marker, pending);
            if (!Remove(pending)) throw new IOException("专用浏览器仍被占用，下次启动将重试清理。");
        }
    }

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
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("专用登录窗口当前需要 Windows。");
        var edge = Edge();
        Directory.CreateDirectory(root);
        if (Linked(root)) throw new InvalidOperationException("专用浏览器目录不允许链接。");
        using var guard = retain ? new FileStream(Path.Combine(root, "profile.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None) : null;
        Recover();
        var saved = Profiles().SingleOrDefault();
        var marker = saved ?? Path.Combine(root, Guid.NewGuid().ToString("N") + ".pending");
        var profile = Path.ChangeExtension(marker, null);
        using var lease = new FileStream(marker, saved == null ? FileMode.CreateNew : FileMode.Open,
            FileAccess.ReadWrite, FileShare.None);
        bool keep = saved != null;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(profile) && (saved == null || Linked(profile)))
                throw new InvalidOperationException("无法打开专用登录环境。");
            Directory.CreateDirectory(profile);
            // 交互期间只运行独立的官方浏览器，无调试端口、脚本或自动填写。
            var startInfo = new ProcessStartInfo(edge)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = {
                    "--user-data-dir=" + profile, "--no-first-run", "--no-default-browser-check",
                    "--disable-background-mode", "--disable-sync", "--disable-extensions",
                    "--new-window", start.AbsoluteUri
                }
            };
            using (var process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法打开专用浏览器。"))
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
            // 官网窗口完全关闭后仅在离线环境交接，只请求本站根路径适用的数据。
            var jar = await ReadProfile(edge, profile, null, ct);
            if (retain && jar.Count > 0) keep = true;
            return jar;
        }
        catch (Exception e) when (e is PlaywrightException or CookieException or System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException("专用登录环境无法完成交接，请关闭窗口后重试。");
        }
        finally
        {
            lease.Close();
            if (keep && saved == null) File.Move(marker, Path.ChangeExtension(marker, ".retained"));
            if (!keep)
                for (int i = 0; i < 5 && !Remove(marker); i++)
                    await Task.Delay(150);
        }
    }

    private async Task<CookieContainer> ReadProfile(string edge, string profile,
        Func<IBrowserContext, CancellationToken, Task>? visit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var driver = await Playwright.CreateAsync();
        await using var context = await driver.Chromium.LaunchPersistentContextAsync(profile, new()
        {
            ExecutablePath = edge, Headless = true, Offline = true, Timeout = 20000,
            ChromiumSandbox = true, ServiceWorkers = ServiceWorkerPolicy.Block, AcceptDownloads = false
        });
        ct.ThrowIfCancellationRequested();
        if (visit != null) await visit(context, ct);
        ct.ThrowIfCancellationRequested();
        var allowed = await context.CookiesAsync([home.AbsoluteUri]);
        var jar = new CookieContainer(128, 128, 8192);
        foreach (var c in allowed)
        {
            if (c.Path != "/" || !accepts(c.Domain, c.Name)) continue;
            var cookie = new System.Net.Cookie(c.Name, c.Value, "/", home.Host) { Secure = true, HttpOnly = c.HttpOnly };
            if (c.Expires > 0) cookie.Expires = DateTimeOffset.FromUnixTimeSeconds((long)c.Expires).UtcDateTime;
            if (!cookie.Expired) jar.Add(cookie);
        }
        ct.ThrowIfCancellationRequested();
        return jar;
    }
}
