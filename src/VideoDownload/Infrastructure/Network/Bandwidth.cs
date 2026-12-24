namespace VideoDownload.Infrastructure.Network;

public enum TransferPurpose { Download, Metadata }

/// <summary>站点只能申请响应配额和按实际字节计费。上限由应用设置统一管理。</summary>
public interface ITransferBudget
{
    int MiB { get; }
    Task<IDisposable> Acquire(string host, CancellationToken ct, TransferPurpose purpose = TransferPurpose.Download);
    Task Wait(int bytes, CancellationToken ct);
}

public sealed class Bandwidth : ITransferBudget, ITransferMonitor
{
    private readonly ConnectionBudget downloads = new(AppPreferences.DefaultConnections, AppPreferences.DefaultHostConnections);
    private readonly AsyncLocal<Session?> current = new();

    public ITransferSession Begin() => current.Value = new Session(current, current.Value);

    // 并行分块继承文件的异步上下文。计数只在下载预算锁内更新，界面只读阶段。
    internal sealed class Session(AsyncLocal<Session?> slot, Session? previous) : ITransferSession
    {
        private int waiting, active;
        private volatile TransferPhase phase = TransferPhase.Preparing;
        public TransferPhase Phase => phase;

        public void Change(int pending, int granted)
        {
            waiting += pending;
            active += granted;
            phase = active > 0 ? TransferPhase.Downloading
                : waiting > 0 ? TransferPhase.WaitingForConnection : TransferPhase.Preparing;
        }

        public void Dispose() => slot.Value = previous;
    }

    // 长响应不能占用页面与预检名额，即使两者来自同一主机。字节仍走同一个限速器。
    private readonly ConnectionBudget metadata = new(2, 1);

    public void Configure(AppPreferences settings) =>
        Configure(settings.MaxDownloadConnections, settings.Limit, settings.MaxConnectionsPerHost);

    public void Configure(int maxConnections, int limit, int hostLimit = AppPreferences.DefaultHostConnections)
    {
        MiB = limit;
        downloads.Configure(Math.Clamp(maxConnections, 1, AppPreferences.ConnectionCeiling),
            Math.Clamp(hostLimit, 1, AppPreferences.HostConnectionCeiling));
    }

    public Task<IDisposable> Acquire(string host, CancellationToken ct, TransferPurpose purpose = TransferPurpose.Download) =>
        purpose == TransferPurpose.Metadata ? metadata.Acquire(host, ct) : downloads.Acquire(host, ct, current.Value);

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
