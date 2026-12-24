namespace VideoDownload.Core;

public class AppPreferences : IMediaToolSettings
{
    public string Directory { get; set; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "拾流"
        );
    public bool Dark { get; set; } = true;
    public string? MediaToolDirectory { get; set; }
    public int Parallel { get; set; } = 2;
    public int FilesPerJob { get; set; } = 2;
    public Dictionary<string, int> SiteDownloadLimits { get; set; } = [];
    public int DownloadLimit(ISite site) => site.DefaultDownloadLimit is int fallback
        ? Math.Clamp(SiteDownloadLimits.GetValueOrDefault(site.Id, fallback), 1, 4)
        : int.MaxValue;
    public int RangesPerFile { get; set; } = 2;
    public const int DefaultConnections = 16, DefaultHostConnections = 8;
    public const int ConnectionCeiling = 32, HostConnectionCeiling = 16;
    public int MaxDownloadConnections { get; set; } = DefaultConnections;
    public int MaxConnectionsPerHost { get; set; } = DefaultHostConnections;
    public int InspectionParallel { get; set; } = 4;
    public bool SkipDownloaded { get; set; } = true;
    public int Limit { get; set; }
}

/// <summary>沿用扁平快照。选择会话只访问格式偏好，界面设置不包含队列与清理记录。</summary>
public interface IOutputPreferences
{
    Options? DefaultOptions { get; }
    Dictionary<string, Options> ProfilePreferences { get; }
}

public sealed class Settings : AppPreferences, IOutputPreferences
{
    public List<TemporaryOutput> PendingCleanup { get; set; } = [];
    public List<Job> Jobs { get; set; } = [];
    public List<Bookmark> Library { get; set; } = [];
    public Options? DefaultOptions { get; set; }
    public Dictionary<string, Options> ProfilePreferences { get; set; } = [];
}
