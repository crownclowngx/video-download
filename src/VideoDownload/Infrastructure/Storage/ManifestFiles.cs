using VideoDownload.Manifests;

namespace VideoDownload.Infrastructure.Storage;

public sealed class ManifestFiles(LocalData local) : IManifestFiles
{
    private string Root => local.Location("manifests");
    private string Entry(Guid key) => Path.Combine(Root, $"{key:N}.json");

    public IEnumerable<Guid> Entries() => !Directory.Exists(Root) ? [] :
        Directory.EnumerateFiles(Root, "*.json").OrderByDescending(File.GetLastWriteTimeUtc)
            .Select(Path.GetFileNameWithoutExtension).Where(x => Guid.TryParseExact(x, "N", out _))
            .Select(x => Guid.Parse(x!)).ToArray();

    public byte[] Load(Guid key) => File.ReadAllBytes(Entry(key));
    public void Delete(Guid key) => File.Delete(Entry(key));
    public void Save(Guid key, byte[] data)
    {
        Directory.CreateDirectory(Root);
        LocalData.Atomic(Entry(key), data);
    }

    private void CheckPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//") ||
            !Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFullPath(path).StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择应用数据目录以外的本地 JSON 文件。");
    }

    public bool IsManaged(string path) => string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)),
        local.Location("courses"), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public byte[] Read(string path)
    {
        CheckPath(path);
        using var stream = File.OpenRead(path);
        ManifestFormat.CheckSize(stream.Length);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    public void Write(string path, byte[] data, string? expectedHash)
    {
        CheckPath(path);
        // 交换文件在用户目录内，不能借用或覆盖同名 .new 文件。
        string temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                stream.Write(data);
                stream.Flush(true);
            }
            if (expectedHash != null && ManifestLibrary.Hash(Read(path)) != expectedHash)
                throw new IOException("文件在确认期间已改变，请另存副本。");
            File.Move(temp, path, expectedHash != null);
        }
        finally { File.Delete(temp); }
    }
}
