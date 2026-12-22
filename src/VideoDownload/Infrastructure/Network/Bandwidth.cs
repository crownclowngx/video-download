namespace VideoDownload.Infrastructure.Network;

public enum TransferPurpose { Download, Metadata }

/// <summary>站点只能申请响应配额和按实际字节计费。上限由应用设置统一管理。</summary>
public interface ITransferBudget
{
    int MiB { get; }
    Task<IDisposable> Acquire(string host, CancellationToken ct, TransferPurpose purpose = TransferPurpose.Download);
    Task Wait(int bytes, CancellationToken ct);
}

public sealed class Bandwidth : ITransferBudget
{
    private readonly ConnectionBudget downloads = new(4, 2);
    // 长响应不能占用页面与预检名额，即使两者来自同一主机。字节仍走同一个限速器。
    private readonly ConnectionBudget metadata = new(2, 1);

    public void Configure(int parallel, int limit, int hostLimit = 2)
    {
        MiB = limit;
        downloads.Configure(Math.Max(4, parallel), Math.Clamp(hostLimit, 2, 4));
    }

    public Task<IDisposable> Acquire(string host, CancellationToken ct, TransferPurpose purpose = TransferPurpose.Download) =>
        (purpose == TransferPurpose.Metadata ? metadata : downloads).Acquire(host, ct);

    private readonly SemaphoreSlim gate = new(1, 1);
    private long due;
    private int limit;
    public int MiB
    {
        get => Volatile.Read(ref limit);
        set => Volatile.Write(ref limit, Math.Max(0, value));
    }

    // 短读按实际字节计费，使用绝对截止时间吸收定时器误差。空闲后最多补发 50 ms。
    public async Task Wait(int bytes, CancellationToken ct)
    {
        if (MiB == 0)
            return;
        await gate.WaitAsync(ct);
        try
        {
            var speed = MiB;
            if (speed == 0)
                return;
            var now = Stopwatch.GetTimestamp();
            due = Math.Max(due, now - Stopwatch.Frequency / 20)
                + (long)(bytes / (1048576d * speed) * Stopwatch.Frequency);
            while (MiB > 0)
            {
                var delay = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due);
                if (delay.TotalMilliseconds < 1)
                    break;
                await Task.Delay(delay, ct);
            }
        }
        finally
        {
            gate.Release();
        }
    }
}
