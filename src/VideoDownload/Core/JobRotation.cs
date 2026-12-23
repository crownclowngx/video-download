namespace VideoDownload.Core;

/// <summary>按上一次启动次序轮转，未运行的任务按清单顺序优先。手动置顶只影响下一轮。</summary>
internal sealed class JobRotation
{
    private readonly Dictionary<Guid, long> turns = [];
    private long turn;

    public IEnumerable<Job> Order(IEnumerable<Job> ready) =>
        ready.OrderBy(job => turns.GetValueOrDefault(job.Id));

    public void Prioritize(Job job) => turns[job.Id] = -1;
    public void Started(Job job) => turns[job.Id] = ++turn;
    public void Forget(Job job) => turns.Remove(job.Id);
}
