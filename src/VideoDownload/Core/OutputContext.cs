namespace VideoDownload.Core;

/// <summary>预检与保存清单只读取占用、历史和本次核对需要的设置。</summary>
public interface IOutputContext
{
    IReadOnlyList<Job> Jobs { get; }
    bool SkipDownloaded { get; }
    int InspectionParallel { get; }
    IOutputStorage Storage { get; }
}

public interface IOutputStorage
{
    bool Exists(string path);
    (long Length, DateTime WriteUtc)? Inspect(string path);
    void CheckDirectory(string directory, long estimated);
}

public interface IMediaToolSettings
{
    string? MediaToolDirectory { get; }
}

public interface IUserWorkspace : IOutputContext
{
    IOutputPreferences OutputPreferences { get; }
    AppPreferences Preferences { get; }
    BookmarkLibrary Library { get; }
    event Action? StorageChanged;
    string? StorageError { get; }
    bool SavePreferences();
}

internal static class OutputConflicts
{
    public static string? Conflict(this IOutputContext context, Output output)
    {
        if (context.Storage.Exists(output.Path)) return "已存在";
        return context.Jobs.Where(j => j.Finished == null).SelectMany(j => j.Files)
            .Any(e => !e.Done && string.Equals(output.Path, e.Output.Path, StringComparison.OrdinalIgnoreCase))
            ? "队列中已有" : null;
    }
}
