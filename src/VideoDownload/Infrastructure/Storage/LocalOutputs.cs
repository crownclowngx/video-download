using System.Runtime.InteropServices;
using System.Text;
using VideoDownload.Optimization;

namespace VideoDownload.Infrastructure.Storage;

// 下载预检可在后台运行。只交换完整快照，不跨线程枚举另一个队列。
public sealed class OutputReservations
{
    private volatile HashSet<string> targets = new(StringComparer.OrdinalIgnoreCase);
    public void Replace(IEnumerable<string> paths) =>
        targets = paths.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
    public bool Contains(string path) => targets.Contains(Path.GetFullPath(path));
}

public sealed class LocalOutputs(IUserWorkspace workspace, OutputReservations reservations, ClipScratch scratch) : IClipStorage
{
    public IEnumerable<string> Downloads => workspace.Jobs.Where(j => j.Finished == null)
        .SelectMany(j => j.Files).Where(e => !e.Done).Select(e => Path.GetFullPath(e.Output.Path));
    public void Reserve(IEnumerable<string> paths) => reservations.Replace(paths);
    public void Check(string path) => CheckPath(path);
    public Scratch Stage(string target)
    {
        Check(target);
        var dir = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        return scratch.Begin(dir.FullName);
    }
    public long Available(string root) => new DriveInfo(root).AvailableFreeSpace;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathName(string path, StringBuilder buffer, uint size);

    // 对直接选择、递归扫描、尚未创建的成品和恢复任务使用完全相同的祖先检查。
    internal static void CheckPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\"))
            throw new IOException("请使用完整的常规文件路径。");
        var full = Path.GetFullPath(path);
        for (string? p = Path.TrimEndingDirectorySeparator(full); p != null; p = Path.GetDirectoryName(p))
        {
            var name = Path.GetFileName(p);
            if (TemporaryDirectory.IsPrivate(name) || name.StartsWith("shiliu-preview-", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".part.mp4", StringComparison.OrdinalIgnoreCase) || name.EndsWith(' ') || name.EndsWith('.'))
                throw new IOException("跳过暂存或保留路径 · " + p);
            FileAttributes attr;
            try { attr = File.GetAttributes(p); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
            if ((attr & FileAttributes.ReparsePoint) != 0)
                throw new IOException("跳过链接 · " + p);
            if (OperatingSystem.IsWindows() && name.Contains('~'))
            {
                var longPath = new StringBuilder(32768);
                if (GetLongPathName(p, longPath, (uint)longPath.Capacity) == 0 ||
                    !Path.GetFileName(longPath.ToString()).Equals(name, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("请使用完整文件名 · " + p);
            }
        }
    }
}
