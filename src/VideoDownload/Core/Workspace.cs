using System.Text.Json.Serialization;

namespace VideoDownload.Core;

public record Bookmark(string Title, string Source, string? Cover, string? Site = null)
{
    public bool Matches(CatalogKey key, Sites sites) =>
        Source == key.Source && (Site ?? sites.Routes.Unique(Source)) == key.Site;
}

public enum Status
{
    Waiting,
    Running,
    Paused,
    Failed,
    Login,
    Restart,
    Completed,
    Skipped,
}

// 仅保存本地定义的失败类别，未知类别和旧快照按任务状态给出提示。
internal enum FailureKind { Unknown = 0, Network = 1, DiskFull = 2, AccessDenied = 3, InvalidData = 4 }

/// <summary>
/// 队列的最小执行和补下单位，Id 同时用于定位私有暂存目录。
/// Restart 是本次重下授权，不能持久化到下一次启动。
/// </summary>
public sealed class Entry(Output output)
{
    public Output Output { get; set; } = output;
    public Guid Id { get; init; } = Guid.NewGuid();
    public Status State { get; set; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal FailureKind Failure { get; set; }

    // 站点的详细说明只在当前会话显示，旧快照中的原始 Error 也不再读回。
    [JsonIgnore]
    public string Error
    {
        get => field ?? State switch
        {
            Status.Login => "请登录后继续。",
            Status.Restart => "当前文件需从头下载。",
            Status.Failed => Failure switch
            {
                FailureKind.Network => "网络请求失败，请检查网络并重试。",
                FailureKind.DiskFull => "磁盘空间不足，请释放空间后重试。",
                FailureKind.AccessDenied => "无法访问保存位置，请更换目录。",
                FailureKind.InvalidData => "数据格式异常，请重试。",
                _ => "下载失败，请重试。",
            },
            _ => "",
        };
        set;
    }
    public string? LoginSite { get; set; }

    [JsonIgnore]
    public string RequiredSite => LoginSite ?? Output.File.Site;

    public long Length { get; set; }
    public DateTime? PublishedWriteUtc { get; set; }
    [JsonIgnore]
    public Transfer? Progress { get; set; }

    // 数值和恢复能力需要跨进程保留，站点提供的阶段文案不进入快照。
    [JsonInclude, JsonPropertyName("Progress")]
    internal Transfer? SavedProgress
    {
        get => Progress == null ? null : Progress with { Stage = "" };
        set => Progress = value == null ? null : value with { Stage = "" };
    }

    [JsonIgnore]
    public bool Restart { get; set; }

    [JsonIgnore]
    public bool Done => State is Status.Completed or Status.Skipped;
}

/// <summary>
/// 用户一次确认对应一个任务，Files 固定提交时的文件清单。
/// 任务状态由文件推导。仍可运行的文件优先执行，全部完成或明确跳过后才归档。
/// </summary>
public sealed class Job
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Title { get; init; }
    public required string Source { get; init; }
    public string? Site { get; init; }
    public string? Cover { get; init; }
    public required string Directory { get; init; }
    public required List<Entry> Files { get; init; }
    public DateTime? Finished { get; set; }
    public bool BatchPaused { get; set; }

    [JsonIgnore]
    public Entry? Active => Files.FirstOrDefault(e => e.State == Status.Running);

    [JsonIgnore]
    public Status State =>
        Finished != null ? Status.Completed
        : Active != null ? Status.Running
        : Files
            .Where(e => !e.Done)
            .Select(e => e.State)
            .OrderBy(s =>
                s switch
                {
                    Status.Waiting => 0,
                    Status.Login => 1,
                    Status.Restart => 2,
                    Status.Failed => 3,
                    _ => 4,
                }
            )
            .FirstOrDefault(Status.Completed);
}

public sealed class Settings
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
    public int RangesPerFile { get; set; } = 2;
    public int InspectionParallel { get; set; } = 4;
    public bool SkipDownloaded { get; set; } = true;
    public int Limit { get; set; }
    public List<TemporaryOutput> PendingCleanup { get; set; } = [];
    public List<Job> Jobs { get; set; } = [];
    public List<Bookmark> Library { get; set; } = [];
    public Options? DefaultOptions { get; set; }
    public Dictionary<string, Options> ProfilePreferences { get; set; } = [];
}

/// <summary>
/// 集中管理队列、历史、站点偏好和资源库。快照只保存稳定引用及界面恢复信息。
/// 临时数据放在目标文件所在卷，凭据由认证策略单独处理。
/// </summary>
public sealed class Workspace
{
    private readonly string state;
    public Settings Data { get; }
    public BookmarkLibrary Library { get; }
    public event Action? StorageChanged;

    // 设置与收藏不会改变调度状态。仅存储进入故障或恢复时通知窗口。
    public bool SavePreferences()
    {
        var previous = StorageError;
        var saved = TrySave();
        if (previous != StorageError) StorageChanged?.Invoke();
        return saved;
    }

    public Workspace(LocalData local)
    {
        state = local.Location("workspace.json");
        try
        {
            Data = File.Exists(state)
                ? JsonSerializer.Deserialize<Settings>(File.ReadAllBytes(state)) ?? new()
                : new();
        }
        // 保留无法解析的原文件，便于人工恢复。新状态不能直接覆盖损坏的旧快照。
        catch (JsonException)
        {
            File.Move(state, state + "." + DateTime.UtcNow.Ticks + ".bak");
            Data = new();
        }
        Library = new BookmarkLibrary(Data.Library, SavePreferences);
        // 进程退出后原运行实例已经消失。等待用户继续，恢复时由站点重新核对断点。
        foreach (var f in Data.Jobs.SelectMany(j => j.Files).Where(e => e.State == Status.Running))
            f.State = Status.Paused;
    }

    public string? StorageError { get; private set; }

    // 任务和清理共享快照。保存失败期间暂停调度和删除，直到最新状态成功落盘。
    internal bool TrySave()
    {
        try
        {
            Save();
            StorageError = null;
            return true;
        }
        catch (Exception e)
        {
            StorageError = "任务保存失败 · " + LocalData.Reason(e);
            return false;
        }
    }

    public void Save() => LocalData.Atomic(state, JsonSerializer.SerializeToUtf8Bytes(Data));

    /// <summary>
    /// 磁盘和未完成队列都可能占用目标名。最终发布还会使用禁止覆盖的移动操作，防止预检后路径被抢占。
    /// </summary>
    public string? Conflict(Output output)
    {
        if (File.Exists(output.Path) || Directory.Exists(output.Path))
            return "已存在";
        if (
            Data
                .Jobs.Where(j => j.Finished == null)
                .SelectMany(j => j.Files)
                .Any(e =>
                    !e.Done
                    && string.Equals(output.Path, e.Output.Path, StringComparison.OrdinalIgnoreCase)
                )
        )
            return "队列中已有";
        return null;
    }

    /// <summary>
    /// 检查磁盘空间，并实际创建一个关闭即删除的临时文件，以验证当前目录可写。
    /// </summary>
    public static void CheckDirectory(string directory, long estimated)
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
