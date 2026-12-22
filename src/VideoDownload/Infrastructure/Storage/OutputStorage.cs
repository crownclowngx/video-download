namespace VideoDownload.Infrastructure.Storage;

public sealed class OutputStorage(OutputReservations? reservations = null) : IOutputStorage
{
    public bool Exists(string path) => File.Exists(path) || Directory.Exists(path) || reservations?.Contains(path) == true;

    public (long Length, DateTime WriteUtc)? Inspect(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? (file.Length, file.LastWriteTimeUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// 检查磁盘空间，并实际创建一个关闭即删除的临时文件，以验证当前目录可写。
    /// </summary>
    public void CheckDirectory(string directory, long estimated)
    {
        Directory.CreateDirectory(directory);
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory))!);
        if (drive.IsReady && drive.AvailableFreeSpace < estimated)
            throw new IOException("磁盘空间不足，请更换目录。");
        using var probe = new FileStream(
            Path.Combine(directory, Path.GetRandomFileName()),
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            1,
            FileOptions.DeleteOnClose
        );
    }
}
