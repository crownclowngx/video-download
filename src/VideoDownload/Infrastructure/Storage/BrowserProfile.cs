namespace VideoDownload.Infrastructure.Storage;

/// <summary>每次访问拥有独立的 InPrivate 宿主目录。若主程序先退出，下次打开时回收遗留目录。</summary>
internal sealed class BrowserProfile : IDisposable
{
    private readonly FileStream lease;
    private readonly string owner;
    public string Folder { get; }

    public BrowserProfile()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "Shiliu", "WebLogin"));
        foreach (var marker in root.EnumerateFiles("*.lock"))
        {
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(marker.Name), "N", out _))
                Remove(marker.FullName);
        }
        Folder = Path.Combine(root.FullName, Guid.NewGuid().ToString("N"));
        owner = Folder + ".lock";
        lease = new FileStream(owner, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    public async Task ReleaseAfterExit(int pid)
    {
        try
        {
            using var browser = Process.GetProcessById(pid);
            await browser.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally { Dispose(); }
    }

    public void Dispose()
    {
        lease.Dispose();
        Remove(owner);
    }

    private static void Remove(string marker)
    {
        try
        {
            using var guard = new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var path = Path.ChangeExtension(marker, null);
            if (Directory.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                Directory.Delete(path, true);
            guard.Close();
            File.Delete(marker);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
