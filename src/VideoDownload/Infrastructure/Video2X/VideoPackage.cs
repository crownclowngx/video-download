using System.IO.Compression;
using System.Security.Cryptography;
using VideoDownload.Optimization;

namespace VideoDownload.Infrastructure.Video2X;

internal static class VideoPackage
{
    private const string FileName = "video2x-windows-amd64.zip";
    private const string Release = "6.4.0/" + FileName;
    private const string Digest = "0337B6DCAE2BAD2FD13E43FBDB73EF728D2F6289F37CC3617E87AC3A1A5CF793";
    public const string Mirror = "https://files.k4yt3x.com/projects/video2x/" + Release;
    public const string GitHub = "https://github.com/k4yt3x/video2x/releases/download/" + Release;
    public const string SourceForge = "https://sourceforge.net/projects/video2x.mirror/files/" + Release + "/download";

    public static async Task<Engine> Install(string archive, string target,
        Func<string, CancellationToken, Task<Engine>> inspect, CancellationToken ct)
    {
        // 固定完整发行包，在同一只读句柄上校验和解压，校验前不解析或运行任何内容。
        await using var input = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length != 196989277 || Convert.ToHexString(await SHA256.HashDataAsync(input, ct)) != Digest)
            throw new InvalidDataException($"安装包校验失败，请下载 Video2X 6.4.0 命令行版 {FileName}。");
        input.Position = 0;
        if (Directory.Exists(target) && (new DirectoryInfo(target).LinkTarget != null ||
            Directory.EnumerateFileSystemEntries(target).Any()))
            throw new IOException("默认目录已有文件或链接。请先选择已有目录，或将原目录移走后再导入。");

        var stage = target + ".install-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(stage);
        try
        {
            await ZipFile.ExtractToDirectoryAsync(input, stage, ct);
            var engine = await inspect(stage, ct);
            ct.ThrowIfCancellationRequested();
            // 手动解压入口可能已创建空目录。仅移除空目录，不覆盖已有文件。
            if (Directory.Exists(target)) Directory.Delete(target);
            Directory.Move(stage, target);
            return engine with { Directory = target };
        }
        finally
        {
            try { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
