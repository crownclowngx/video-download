namespace VideoDownload.Optimization;

public sealed record Clip(string Source, string Relative, long Bytes, long Modified, int Width, int Height,
    double Seconds, double Fps, int AudioTracks = 0, bool ConvertAudio = false, bool Subtitles = false)
{
    public string Name => Path.GetFileName(Source);
    public double Weight => Seconds * (Fps > 0 ? Fps : 1);

    public void Check()
    {
        var file = new FileInfo(Source);
        if (!file.Exists || file.Length != Bytes || file.LastWriteTimeUtc.Ticks != Modified)
            throw new IOException("原视频已移动或发生变化，请重新选择。");
    }
}

public enum Preset { Course, Board, Camera }
public enum Destination { Original, Sibling, Custom }
public record Recipe(Preset Mode = Preset.Course, int Scale = 2, int Quality = 0, bool Hevc = false,
    int Device = -1, string Suffix = "-优化", Destination Location = Destination.Original, string Folder = "")
{
    public bool Valid => Enum.IsDefined(Mode) && Enum.IsDefined(Location) && Scale is >= 2 and <= 4 && Quality is >= 0 and <= 2
        && !string.IsNullOrWhiteSpace(Suffix) && Suffix == Suffix.Trim()
        && Suffix.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && (Location != Destination.Custom || Path.IsPathFullyQualified(Folder));

    public string Target(Clip clip, string root)
    {
        if (!Valid) throw new InvalidDataException("请核对文件名后缀和输出目录。");
        var dir = Location switch
        {
            Destination.Original => Path.GetDirectoryName(clip.Source)!,
            Destination.Sibling => Path.Combine(root + "-优化", Path.GetDirectoryName(clip.Relative)!),
            _ => Path.Combine(Folder, Path.GetFileName(root), Path.GetDirectoryName(clip.Relative)!)
        };
        return Path.GetFullPath(Path.Combine(dir, Path.GetFileNameWithoutExtension(clip.Name) + Suffix + ".mp4"));
    }
}

public record Scan(string Root, List<Clip> Files, List<string> Issues);
public record Engine(string Directory, string Version, string[] Devices);
public record Reading(string Stage, double Fraction = 0, double Speed = 0);
public record Comparison(string Folder, int Frames, double Speed) : IDisposable
{
    public string Frame(int frame) => Path.Combine(Folder, $"{frame + 1:D3}.jpg");
    public void Dispose()
    {
        try { Directory.Delete(Folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public interface IClipProcessor
{
    string DirectoryPath { get; }
    Task SelectDirectory(string? directory, CancellationToken ct);
    Task<Engine> Inspect(string? directory, CancellationToken ct);
    Task<Scan> Scan(string[] paths, IProgress<string> progress, CancellationToken ct);
    Task<string> Fingerprint(Recipe recipe, CancellationToken ct);
    Task Process(Clip clip, Recipe recipe, string staging, IProgress<Reading> progress, CancellationToken ct);
    Task<byte[]> Still(Clip clip, double start, CancellationToken ct);
    Task<Comparison> Compare(Clip clip, Recipe recipe, double start, IProgress<Reading> progress, CancellationToken ct);
}

public enum ClipState { Waiting, Running, Finished, Failed, Interrupted }
public sealed record WorkItem(Clip Input, string Target)
{
    public ClipState State { get; set; }
    public string? Digest { get; set; }
    public string? Failure { get; set; }
}

public sealed record Batch(string Title, Recipe Settings, string EngineKey, List<WorkItem> Files)
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public ClipState State()
    {
        if (Files.Any(x => x.State == ClipState.Running)) return ClipState.Running;
        if (Files.Any(x => x.State == ClipState.Waiting)) return ClipState.Waiting;
        if (Files.Any(x => x.State is ClipState.Failed or ClipState.Interrupted)) return ClipState.Failed;
        return ClipState.Finished;
    }
}

public static class Planning
{
    public static List<WorkItem> Prepare(string root, IEnumerable<Clip> selected, Recipe options,
        IEnumerable<string> reserved, bool skip, out int conflicts)
    {
        var used = new HashSet<string>(reserved, StringComparer.OrdinalIgnoreCase);
        var plan = new List<WorkItem>();
        conflicts = 0;
        foreach (var clip in selected)
        {
            clip.Check();
            string target = options.Target(clip, root);
            string candidate = target;
            for (int n = 2; Path.Exists(candidate) || used.Contains(candidate); n++)
            {
                if (n == 2) conflicts++;
                if (skip) break;
                candidate = Path.Combine(Path.GetDirectoryName(target)!,
                    $"{Path.GetFileNameWithoutExtension(target)} ({n}).mp4");
            }
            if (skip && (Path.Exists(candidate) || used.Contains(candidate))) continue;
            used.Add(candidate);
            plan.Add(new(clip, candidate));
        }
        return plan;
    }
}
