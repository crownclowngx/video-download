namespace VideoDownload.Core;

/// <summary>
/// 所有媒体传输共享一个限速入口。按本次读取的实际字节数折算等待时间，
/// 串行计入总预算，避免同时运行的每个任务各自占用完整限额。零表示不限速。
/// </summary>
public sealed class Bandwidth
{
    private readonly SemaphoreSlim gate = new(1, 1);
    public int MiB { get; set; }

    public async Task Wait(int bytes, CancellationToken ct)
    {
        if (MiB <= 0)
            return;
        await gate.WaitAsync(ct);
        try
        {
            if (MiB > 0)
                await Task.Delay(TimeSpan.FromSeconds(bytes / (1048576d * MiB)), ct);
        }
        finally
        {
            gate.Release();
        }
    }
}
