namespace VideoDownload.Core;

/// <summary>与任务状态同一快照保存的清理凭据。仅保存稳定 ID 和成品路径。</summary>
public sealed record TemporaryOutput(Guid Id, string Target)
{
    internal static TemporaryOutput For(Entry file) => new(file.Id, file.Output.Path);
}

/// <summary>基础设施只定位并检查指定的私有目录，不访问任务或工作区快照。</summary>
public interface ITemporaryFiles
{
    string PathFor(TemporaryOutput output);
    void Prepare(string path);
    long Inspect(TemporaryOutput output, bool delete);
}

/// <summary>队列按输出定位同卷暂存目录。清理开始即登记占用，关窗等待占用结束。</summary>
public interface ITemporaryStorage
{
    string DirectoryPath(Entry file);
    void Prepare(string path);
    bool Busy { get; }
    TemporaryOutput[] PendingCleanup { get; }
    Task<(long Bytes, List<string> Errors)> Cleanup(IEnumerable<TemporaryOutput> records, bool delete);
}
