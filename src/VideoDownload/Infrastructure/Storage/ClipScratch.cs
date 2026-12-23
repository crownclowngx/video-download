using VideoDownload.Optimization;

namespace VideoDownload.Infrastructure.Storage;

// 每次处理先登记，再创建文件。登记保持独占，另一窗口/进程不能回收仍在使用的临时文件。
public sealed class ClipScratch(LocalData local)
{
    private string Registry => local.Location("optimization-temp");
    private static string Name(Guid id, string folder) => folder.Length == 0
        ? Path.Combine(Path.GetTempPath(), $"shiliu-preview-{id:N}")
        : Path.Combine(folder, $".shiliu-{id:N}.part.mp4");

    public Scratch Begin(string folder = "")
    {
        if (folder.Length > 0) LocalOutputs.CheckPath(folder);
        Directory.CreateDirectory(Registry);
        var id = Guid.NewGuid();
        var path = Name(id, folder);
        var marker = Path.Combine(Registry, $"{id:N}.pending");
        if (Path.Exists(path)) throw new IOException("暂存文件已存在。");
        var handle = File.Open(marker, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            JsonSerializer.Serialize(handle, folder);
            handle.Flush(true);
            if (folder.Length == 0) Directory.CreateDirectory(path);
            return new(path, () => Release(handle, id));
        }
        catch { handle.Dispose(); throw; }
    }

    private static void Release(FileStream handle, Guid id)
    {
        try
        {
            using (handle)
            {
                handle.Position = 0;
                var folder = JsonSerializer.Deserialize<string>(handle) ?? throw new JsonException();
                var path = Name(id, folder);
                LocalOutputs.CheckPath(Path.GetDirectoryName(path)!);
                if (folder.Length > 0)
                {
                    File.Delete(path + ".video.part.mp4");
                    File.Delete(path);
                }
                else if (Directory.Exists(path))
                {
                    if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return;
                    foreach (var file in Directory.EnumerateFiles(path))
                    {
                        var name = Path.GetFileName(file);
                        if (name is "source.mkv" or "result.mp4" or "still.jpg" ||
                            (name.Length == 7 && name.EndsWith(".jpg") && int.TryParse(name.AsSpan(0, 3), out _)) ||
                            (name.EndsWith(".png") && Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _)))
                            File.Delete(file);
                    }
                    Directory.Delete(path);
                }
            }
            File.Delete(handle.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { /* 被占用、链接或含有陌生文件时保留登记。 */ }
    }

    public void Recover()
    {
        try
        {
            if (!Directory.Exists(Registry)) return;
            foreach (var marker in Directory.EnumerateFiles(Registry, "*.pending"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(marker), "N", out var id)) continue;
                try
                {
                    if (!File.GetAttributes(marker).HasFlag(FileAttributes.ReparsePoint))
                        Release(File.Open(marker, FileMode.Open, FileAccess.Read, FileShare.None), id);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
