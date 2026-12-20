namespace VideoDownload.Infrastructure.Storage;

/// <summary>持久化一个完整快照。任务恢复和调度策略由 Core 决定。</summary>
public sealed class WorkspaceFile(LocalData local) : IWorkspaceStore
{
    private static readonly JsonSerializerOptions Options = new() { RespectNullableAnnotations = true };
    private readonly string state = local.Location("workspace.json");

    public Settings Load()
    {
        try
        {
            return File.Exists(state)
                ? JsonSerializer.Deserialize<Settings>(File.ReadAllBytes(state), Options) ?? new()
                : new();
        }
        // 保留无法解析的原文件，便于人工恢复。新状态不能直接覆盖损坏的旧快照。
        catch (JsonException)
        {
            File.Move(state, state + "." + DateTime.UtcNow.Ticks + ".bak");
            return new();
        }
    }

    public void Save(Settings snapshot) => LocalData.Atomic(state, JsonSerializer.SerializeToUtf8Bytes(snapshot, Options));
}
