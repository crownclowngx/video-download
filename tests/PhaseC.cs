#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Providers.Bilibili;

static void Check(bool passed, string description)
{
    if (!passed)
        throw new Exception(description);
    Console.WriteLine("PASS " + description);
}

var directory = Directory.CreateTempSubdirectory("shiliu-phase-c-");
try
{
    var source = new Objects();
    using var api = new BiliApi(source);
    var budget = new Bandwidth();
    var limits = new AppPreferences { RangesPerFile = 1 };
    await new BiliTransfer(api, budget, new OutputStorage(), limits).Fetch(
        [new Uri("https://media.example.test/serial")], Path.Combine(directory.FullName, "serial.part"),
        "serial", source.Payload.Length, false, (_, _, _, _) => { }, default);
    Check(source.Peak == 1, "单文件分块设为 1 时 B 站串行请求");
    source.Offsets.Clear();
    var path = Path.Combine(directory.FullName, "video.part");
    var url = new Uri("https://media.example.test/content?signature=private");
    using var stop = new CancellationTokenSource();
    source.Interrupt = stop;
    Task Fetch(CancellationToken token = default) =>
        new BiliTransfer(api, budget, new OutputStorage()).Fetch([url], path, "media", source.Payload.Length,
            false, (_, _, _, _) => { }, token);
    try { await Fetch(stop.Token); throw new Exception("中断无效"); }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    var meta = File.ReadAllText(path + ".json");
    var saved = JsonNode.Parse(meta)!["Blocks"]!.AsObject();
    Check(saved.Count >= 2 && !meta.Contains("private"), "取消后已完成块具有摘要且没有临时签名");
    source.Interrupt = null;

    var invalid = JsonNode.Parse(meta)!.AsObject();
    invalid.Remove("BlockSize");
    File.WriteAllText(path + ".json", invalid.ToJsonString());
    var requests = source.Offsets.Count;
    try { await Fetch(); throw new Exception("不应推断块长"); }
    catch (RestartRequired) { }
    Check(source.Offsets.Count == requests, "缺失块长时不猜测分块布局");
    invalid["Version"] = 1;
    invalid["BlockSize"] = 8 << 20;
    File.WriteAllText(path + ".json", invalid.ToJsonString());
    try { await Fetch(); throw new Exception("不应复用未知断点版本"); }
    catch (RestartRequired) { }
    Check(source.Offsets.Count == requests, "非当前断点版本要求确认重下");
    File.WriteAllText(path + ".json", meta);
    // 模拟乱序写入把文件扩至末尾，但后续块来不及提交清单的磁盘现场。
    using (var sparse = File.OpenWrite(path))
        sparse.SetLength(source.Payload.Length);
    source.Version = "changed";
    try { await Fetch(); throw new Exception("不能混入另一版本"); }
    catch (RestartRequired) { }
    Check(File.ReadAllText(path + ".json") == meta, "等长改版保留原分块清单");
    source.Version = "original";
    foreach (var status in new[] { HttpStatusCode.OK, HttpStatusCode.RequestedRangeNotSatisfiable,
        HttpStatusCode.PreconditionFailed })
    {
        source.RejectRange = status;
        try { await Fetch(); throw new Exception("不能拼入非分块响应"); }
        catch (RestartRequired) { }
        Check(File.ReadAllText(path + ".json") == meta, $"分块收到 {(int)status} 时保留已验证记录");
    }
    source.RejectRange = null;
    var original = url;
    url = new UriBuilder(original) { Host = "other.example.test" }.Uri;
    var sent = source.Offsets.Count;
    try { await Fetch(); throw new Exception("来源不同不应拼接"); }
    catch (RestartRequired) { }
    Check(source.Offsets.Count == sent, "跨主机时不把原 ETag 用于另一来源");
    url = new UriBuilder(original) { Query = "signature=renewed" }.Uri;
    using (var corrupt = File.OpenWrite(path))
        corrupt.WriteByte((byte)(source.Payload[0] ^ 1));
    source.Offsets.Clear();
    source.FailBlockOnce = true;
    await Fetch();
    Check(source.Offsets.Count(start => start == 0) == 2,
        "单块故障仅重试该块，其他工作项可以继续");
    Check(source.Offsets.Contains(0)
        && saved.All(item => item.Key == "0" || !source.Offsets.Contains(long.Parse(item.Key)))
        && (await File.ReadAllBytesAsync(path)).SequenceEqual(source.Payload),
        "重启后只补损坏或缺失块，尾块精确且结果逐字节一致");
    var before = source.Offsets.Count;
    await Fetch();
    Check(source.Offsets.Count == before, "完整分块成品可直接重用");
    var transfer = new BiliTransfer(api, budget, new OutputStorage());
    source.LimitOnce = true;
    var watch = Stopwatch.StartNew();
    await transfer.Fetch([url], path + ".slice", "slice", 37, false, (_, _, _, _) => { }, default,
        new(1L << 33, 37));
    Check(watch.Elapsed >= TimeSpan.FromSeconds(1) && new FileInfo(path + ".slice").Length == 37,
        "遵守 429 冷却并正确读取 8 GiB 偏移");
    var basicSource = new Objects();
    using var basicApi = new BiliApi(basicSource, BiliDownloadPolicy.Basic);
    var basic = new BiliTransfer(basicApi, budget, new OutputStorage());
    Task Load(BiliTransfer client, string file, CancellationToken token = default) =>
        client.Fetch([url], file, "media", basicSource.Payload.Length, false, (_, _, _, _) => { }, token);

    var basicPath = path + ".basic";
    await Load(basic, basicPath);
    Check(basicSource.Offsets.Count == 1 && (await File.ReadAllBytesAsync(basicPath)).SequenceEqual(basicSource.Payload),
        "关闭优化后符合分块条件的新文件仍只请求一次");
    basicSource.FailBlockOnce = true;
    try { await Load(basic, path + ".error"); throw new Exception("不应重试"); }
    catch (HttpRequestException) { }
    Check(basicSource.Offsets.Count == 2, "基础模式不自动重试传输错误");
    basicSource.Offsets.Clear();
    File.WriteAllText(path + ".json", meta);
    await Load(basic, path);
    Check(basicSource.Offsets.Count > 0 && saved.All(item => !basicSource.Offsets.Contains(long.Parse(item.Key)))
        && (await File.ReadAllBytesAsync(path)).SequenceEqual(basicSource.Payload),
        "关闭分块后按当前清单只补缺块");

    var customized = BiliDownloadPolicy.Basic with
    {
        Ranges = new BiliRangePolicy(BlockSize: 4 << 20, ProbeMilliseconds: 0)
    };
    var customSource = new Objects();
    using var customApi = new BiliApi(customSource, customized);
    using var interruptCustom = new CancellationTokenSource();
    customSource.Interrupt = interruptCustom;
    var customPath = path + ".custom";
    try
    {
        await Load(new BiliTransfer(customApi, budget, new OutputStorage()), customPath, interruptCustom.Token);
        throw new Exception("自定义分块未触发");
    }
    catch (OperationCanceledException) when (interruptCustom.IsCancellationRequested) { }
    var customPoint = JsonNode.Parse(File.ReadAllText(customPath + ".json"))!;
    var credited = customPoint["Blocks"]!.AsObject();
    basicSource.Offsets.Clear();
    await Load(basic, customPath);
    Check((int)customPoint["BlockSize"]! == 4 << 20 && customSource.Offsets.Contains(4 << 20)
        && credited.All(item => !basicSource.Offsets.Contains(long.Parse(item.Key)))
        && (await File.ReadAllBytesAsync(customPath)).SequenceEqual(basicSource.Payload),
        "仅开启自定义分块时保存布局，切回单路后按原块长恢复");
    var basicCatalog = new BiliCatalog(basicApi);
    await Task.WhenAll(basicCatalog.Resolve("av123", default), basicCatalog.Resolve("av123", default));
    await basicCatalog.Resolve("av123", default);
    Check(basicSource.Views == 3, "关闭缓存和请求合并时各会话独立读取目录");

    var catalog = new BiliCatalog(api);
    using var cancelled = new CancellationTokenSource();
    var one = catalog.Resolve("av123", cancelled.Token);
    var two = catalog.Resolve("av123", default);
    cancelled.Cancel();
    try { await one; throw new Exception("应取消第一个等待者"); }
    catch (OperationCanceledException) { }
    var tree = await two;
    tree.Root.Children.Clear();
    Check((await catalog.Resolve("av123", default)).Root.Children.Count > 0 && source.Views == 1,
        "相同元数据请求合并，取消和修改节点不影响另一个会话");
    var auth = new BiliAuth(api, new LocalData(directory.FullName));
    var late = catalog.Resolve("av456", default);
    auth.Logout();
    try { await late; throw new Exception("旧身份不能发布结果"); }
    catch (InvalidOperationException e) when (e.Message.Contains("账号已变化")) { }
    await catalog.Resolve("av123", default);
    Check(source.Views == 3, "退出使缓存与迟到请求同时失效");
    if (args.Contains("--cache"))
    {
        source.DelayView = false;
        var initial = source.Views;
        for (int i = 0; i < 511; i++)
            await catalog.Resolve("av" + (1000 + i), default);
        await catalog.Resolve("av123", default);
        await catalog.Resolve("av9999", default);
        await catalog.Resolve("av1000", default);
        await catalog.Resolve("av123", default);
        Check(source.Views - initial == 513, "详情最多复用 512 条，优先淘汰最久未用项目");
        var last = source.Views;
        await Task.Delay(TimeSpan.FromSeconds(121));
        await catalog.Resolve("av123", default);
        Check(source.Views == last + 1, "投稿详情超过两分钟后重新请求");
    }
    if (args.Contains("--limit"))
    {
        budget.Configure(3, 2);
        watch.Restart();
        var totals = new long[3];
        await Task.WhenAll(Enumerable.Range(0, 3).Select(async id =>
        {
            for (var part = 0; part < 40; part++)
            {
                using var lease = await budget.Acquire(id < 2 ? "same" : "other", default);
                for (int i = 0; i < 8; i++)
                {
                    await budget.Wait(131072, default);
                    totals[id] += 131072;
                }
            }
        }));
        var speed = totals.Sum() / 1048576d / watch.Elapsed.TotalSeconds;
        Check(speed is >= 1.8 and <= 2.2, $"三路总速率 {speed:F3} MiB/s，耗时 {watch.Elapsed}，各路 {string.Join('/', totals)}");
    }
}
finally
{
    directory.Delete(true);
}

sealed class Objects : HttpMessageHandler
{
    public readonly byte[] Payload = new byte[(64 << 20) + 37];
    public readonly ConcurrentBag<long> Offsets = [];
    public CancellationTokenSource? Interrupt;
    public HttpStatusCode? RejectRange;
    public bool LimitOnce, FailBlockOnce;
    public string Version = "original";
    private int active;
    public int Peak;
    public int Views;
    public bool DelayView = true;

    public Objects() => new Random(42).NextBytes(Payload);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri!.Host == "api.bilibili.com")
        {
            Interlocked.Increment(ref Views);
            if (DelayView)
                await Task.Delay(100, token);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"code":0,"data":{"aid":123,"title":"test","pages":[{"cid":12}]}}""")
            };
        }
        if (LimitOnce)
        {
            LimitOnce = false;
            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
            return limited;
        }
        var range = request.Headers.Range!.Ranges.Single();
        long start = range.From!.Value, end = range.To ?? Payload.Length - 1;
        Offsets.Add(start);
        if (request.RequestUri.AbsolutePath == "/serial" && range.To != null)
        {
            var concurrent = Interlocked.Increment(ref active);
            lock (this) Peak = Math.Max(Peak, concurrent);
            await Task.Delay(20, token);
            Interlocked.Decrement(ref active);
        }
        if (Interrupt != null && start >= 24 << 20)
        {
            Interrupt.Cancel();
            token.ThrowIfCancellationRequested();
        }
        if (FailBlockOnce && start == 0)
        {
            FailBlockOnce = false;
            return new(HttpStatusCode.ServiceUnavailable);
        }
        if (RejectRange is { } rejected)
            return new(rejected);
        if (range.To != null && start <= int.MaxValue && request.Headers.IfRange?.EntityTag?.Tag != "\"original\"")
            throw new Exception("缺少强 If-Range 条件");
        var length = checked((int)(end - start + 1));
        var stream = new Body(Payload, start > int.MaxValue ? 0 : (int)start, length, range.To == null);
        var result = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(stream) };
        result.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end,
            start > int.MaxValue ? end + 1 : Payload.Length);
        result.Headers.ETag = new EntityTagHeaderValue("\"" + Version + "\"");
        return result;
    }

    sealed class Body(byte[] data, int offset, int count, bool delay) : MemoryStream(data, offset, count)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (delay && Position == 0)
                await Task.Delay(160, token);
            return await base.ReadAsync(buffer, token);
        }
    }
}
