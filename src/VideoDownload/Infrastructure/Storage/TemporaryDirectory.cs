namespace VideoDownload.Infrastructure.Storage;

/// <summary>只从已登记的成品路径与文件 ID 推导私有目录。工作区不接受任意待删除目录。</summary>
public sealed class TemporaryDirectory : ITemporaryFiles
{
    private const string Prefix = ".shiliu-";
    internal static bool IsPrivate(string name) =>
        name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && name.Length == Prefix.Length + 32 &&
        Guid.TryParseExact(name.AsSpan(Prefix.Length), "N", out _);

    public string PathFor(TemporaryOutput output)
    {
        var target = output.Target;
        if (output.Id == Guid.Empty || string.IsNullOrWhiteSpace(target) || !Path.IsPathFullyQualified(target)
            || Path.GetDirectoryName(Path.GetFullPath(target)) is not { } folder)
            throw new IOException("暂存记录无法验证。");
        return Path.Combine(folder, Prefix + output.Id.ToString("N"));
    }

    private static bool CheckPath(string path)
    {
        var exists = true;
        for (var current = new DirectoryInfo(path); current != null; current = current.Parent)
        {
            // Exists 会把拒绝访问、卷离线等错误也视为不存在。此时必须保留登记以便重试。
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current.FullName); }
            catch (FileNotFoundException) when (current.Parent != null) { exists = false; continue; }
            catch (DirectoryNotFoundException) when (current.Parent != null) { exists = false; continue; }
            if (attributes.HasFlag(FileAttributes.ReparsePoint) || !attributes.HasFlag(FileAttributes.Directory))
                throw new IOException("暂存路径包含链接或非目录，已保留。");
        }
        return exists;
    }

    public void Prepare(string path)
    {
        CheckPath(path);
        Directory.CreateDirectory(path);
        // 恢复前也要拒绝指向工作目录外的链接。
        _ = Contents(new DirectoryInfo(path)).Count();
    }

    private static IEnumerable<FileSystemInfo> Contents(DirectoryInfo root)
    {
        foreach (var item in root.EnumerateFileSystemInfos())
        {
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("暂存中发现链接，已保留。");
            if (item is DirectoryInfo child)
                foreach (var nested in Contents(child))
                    yield return nested;
            yield return item;
        }
    }

    public long Inspect(TemporaryOutput output, bool delete)
    {
        var path = PathFor(output);
        if (!CheckPath(path))
            return 0;
        var directory = new DirectoryInfo(path);
        var items = Contents(directory).ToList();
        var bytes = items.OfType<FileInfo>().Sum(file => file.Length);
        if (delete)
        {
            foreach (var item in items)
                item.Delete();
            directory.Delete();
        }
        return bytes;
    }
}
