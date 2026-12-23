namespace VideoDownload.Providers.Bilibili;

/// <summary>配置只影响新传输的选择。已有块清单按写入时的布局恢复。</summary>
public sealed record BiliRangePolicy(
    int Connections = 2,
    long Threshold = 64L << 20,
    int BlockSize = 8 << 20,
    int ProbeMilliseconds = 120)
{
    internal bool ShouldSplit(long length, long elapsedMilliseconds) =>
        length >= Threshold && elapsedMilliseconds >= ProbeMilliseconds;

    internal void Validate()
    {
        if (Connections < 2 || BlockSize <= 0 || Threshold <= BlockSize || ProbeMilliseconds < 0)
            throw new ArgumentException("分块至少需要两路连接，阈值应大于正块长，探测时长不能为负。");
    }
}

/// <summary>站点按需组合传输与目录策略。基础模式保留协议校验、登录和断点恢复。</summary>
public sealed record BiliDownloadPolicy
{
    public static BiliDownloadPolicy Basic { get; } = new();
    public static BiliDownloadPolicy Default { get; } = new()
    {
        Ranges = new(),
        HlsParallelism = 2,
        NetworkRetries = 2,
        AddressRefreshes = 2,
        MergeCatalogRequests = true,
        CacheCapacity = 512,
        CacheLifetime = TimeSpan.FromMinutes(2)
    };

    public BiliRangePolicy? Ranges { get; init; }
    public int HlsParallelism { get; init; } = 1;
    public int NetworkRetries { get; init; }
    public int AddressRefreshes { get; init; }
    public bool MergeCatalogRequests { get; init; }
    public int CacheCapacity { get; init; }
    public TimeSpan CacheLifetime { get; init; }

    internal void Validate()
    {
        Ranges?.Validate();
        if (HlsParallelism < 1 || NetworkRetries is < 0 or > 10 || AddressRefreshes < 0)
            throw new ArgumentException("分片并发必须为正，网络重试范围为 0–10，刷新次数不能为负。");
        if (CacheCapacity < 0 || CacheCapacity > 0 && CacheLifetime <= TimeSpan.Zero)
            throw new ArgumentException("缓存容量不能为负，启用缓存时须设置有效期。");
    }
}
