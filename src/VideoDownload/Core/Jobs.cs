using System.Text.Json.Serialization;

namespace VideoDownload.Core;

public record Bookmark(string Title, string Source, string? Cover, [property: JsonRequired] string Site)
{
    public bool Matches(CatalogKey key) => Site == key.Site && Source == key.Source;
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

// 仅保存本地定义的失败类别，未知类别按任务状态给出提示。
internal enum FailureKind
{
    Unknown = 0, Network = 1, DiskFull = 2, AccessDenied = 3, InvalidData = 4,
    SiteLimit = 5, SiteConfirmation = 6
}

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
    internal bool BatchPaused { get; set; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal FailureKind Failure { get; set; }

    // 站点的详细说明只在当前会话显示。
    [JsonIgnore]
    public string Error
    {
        get => field ?? State switch
        {
            Status.Login => "请登录后继续。",
            Status.Paused when Failure == FailureKind.SiteLimit => "站点限制了请求频率，请稍后手动继续。",
            Status.Paused when Failure == FailureKind.SiteConfirmation => "请先在官网确认访问状态，再手动继续。",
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

    internal volatile ITransferSession? Session;
    internal volatile bool Publishing;

    [JsonIgnore]
    public TransferPhase Phase
    {
        get
        {
            if (Publishing) return TransferPhase.Processing;
            var phase = Session?.Phase;
            if (phase is TransferPhase.Downloading or TransferPhase.WaitingForConnection)
                return phase.Value;
            if (Progress is { Processing: true } or { Recovery: Recovery.Step })
                return TransferPhase.Processing;
            return phase == null && Progress?.Speed > 0 ? TransferPhase.Downloading : TransferPhase.Preparing;
        }
    }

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
    public required string Site { get; init; }
    public string? Cover { get; init; }
    public required string Directory { get; init; }
    public required List<Entry> Files { get; init; }
    public DateTime? Finished { get; set; }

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
