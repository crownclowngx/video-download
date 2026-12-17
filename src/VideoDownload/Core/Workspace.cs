using System.Text.Json.Serialization;

namespace VideoDownload.Core;

public record Bookmark(string Title, string Source, string? Cover);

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

/// <summary>
/// 队列的最小执行和补下单位，Id 同时用于定位私有暂存目录。
/// Restart 是本次重下授权，不能持久化到下一次启动。
/// </summary>
public sealed class Entry(Output output)
{
    public Output Output { get; set; } = output;
    public Guid Id { get; init; } = Guid.NewGuid();
    public Status State { get; set; }
    public string Error { get; set; } = "";
    public string? LoginSite { get; set; }

    [JsonIgnore]
    public string RequiredSite => LoginSite ?? Output.File.Site;

    public long Length { get; set; }
    public Transfer? Progress { get; set; }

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
    public int Limit { get; set; }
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

    public Workspace(LocalData local)
    {
        state = local.Location("workspace.json");
        try
        {
            Data = File.Exists(state)
                ? ReadSettings(File.ReadAllBytes(state))
                : new();
        }
        // 保留无法解析的原文件，便于人工恢复。新状态不能直接覆盖损坏的旧快照。
        catch (JsonException)
        {
            File.Move(state, state + "." + DateTime.UtcNow.Ticks + ".bak");
            Data = new();
        }
        // 进程退出后原运行实例已经消失。等待用户继续，恢复时由站点重新核对断点。
        foreach (var f in Data.Jobs.SelectMany(j => j.Files).Where(e => e.State == Status.Running))
            f.State = Status.Paused;
    }

    // 上一版的媒体字段平铺在 Options 内，普通文件也带 Mode 的默认值。
    // 只转换已知的选项位置，任务凭文件类型区分，避免给普通文件引入额外判重字段。
    private static Settings ReadSettings(byte[] bytes)
    {
        var root = JsonNode.Parse(bytes);
        if (root is not JsonObject settings)
            return root?.Deserialize<Settings>() ?? new();

        static void Upgrade(JsonNode? node, bool? mediaFile = null)
        {
            if (node is not JsonObject options || !options.ContainsKey("Mode") || options.ContainsKey("Media"))
                return;
            var format = options["Format"]?.Deserialize<string>() ?? "";
            var media = mediaFile ?? (format == "");
            var value = media ? options.Deserialize<MediaOptions>() : null;
            options.Clear();
            options["Format"] = format;
            if (value != null)
                options["Media"] = JsonSerializer.SerializeToNode(value);
        }

        Upgrade(settings["DefaultOptions"]);
        if (settings["ProfilePreferences"] is JsonObject preferences)
            foreach (var pair in preferences)
                Upgrade(pair.Value);
        if (settings["Jobs"] is JsonArray jobs)
            foreach (var job in jobs.OfType<JsonObject>())
                if (job["Files"] is JsonArray files)
                    foreach (var entry in files.OfType<JsonObject>())
                        if (entry["Output"] is JsonObject output && output["File"] is JsonObject file)
                            Upgrade(output["Options"], file["Media"]?.Deserialize<bool>() ?? false);
        return settings.Deserialize<Settings>() ?? new();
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
