using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using VideoDownload.Infrastructure.Network;

namespace VideoDownload.Providers.Bilibili;

public readonly record struct MediaByteRange(long Start, long Length)
{
    public long End => checked(Start + (Length - 1));
}

/// <summary>
/// B 站的 HTTP 文件传输实现。完整片段以本地摘要复核，半成品必须再向服务器确认版本。
/// 断点只保存媒体身份、长度、强 ETag 和完成摘要，不持久化带时效的 CDN 地址。
/// </summary>
public sealed partial class BiliTransfer(BiliApi api, ITransferBudget bandwidth, IOutputStorage storage,
    AppPreferences? settings = null)
{
    internal int Parallelism(int policyLimit) =>
        Math.Min(policyLimit, Math.Clamp(settings?.RangesPerFile ?? 4, 1, 4));

    /// <summary>
    /// Digest 仅在流写入完毕且文件已刷盘后生成。长度相等但没有完成摘要时，不能直接作为合并输入。
    /// </summary>
    private record Checkpoint(string Identity, string? ETag, long? Length, string? Digest, long? EntityLength,
        string Origin, int Version, Dictionary<long, string>? Blocks = null, int? BlockSize = null);
    private const int CheckpointVersion = 2;

    private static async Task<string> Digest(string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
    }

    /// <summary>
    /// 下载一条独立轨道或一个有序片段。在短暂连接故障或服务器错误时重新读取断点并有限重试。
    /// identity 由资源标识和本次选中的媒体规格共同构成。
    /// expected 为零表示调用方没有精确长度，不能把码率估算当成硬性校验值。
    /// restart 仅在用户已确认时允许丢弃无法复用的片段，仍会优先复用完整数据。
    /// </summary>
    public async Task Fetch(
        Uri[] urls,
        string path,
        string identity,
        long expected,
        bool restart,
        Action<long, long?, Recovery, double> report,
        CancellationToken ct,
        MediaByteRange? slice = null,
        bool recheck = false,
        Action<string>? waiting = null
    )
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // 自动重试只使用安全断点。用户授权的重下仅覆盖第一次尝试。
                await FetchAttempt(urls, path, identity, expected, restart && (attempt == 0 || recheck),
                    report, ct, slice, recheck, waiting);
                return;
            }
            catch (HttpRequestException e)
                when (attempt < api.Policy.NetworkRetries && !ct.IsCancellationRequested && Transient(e))
            {
                waiting?.Invoke(e.StatusCode == HttpStatusCode.TooManyRequests
                    ? "等待服务器限流解除" : $"网络中断，准备第 {attempt + 1} 次重试");
                await Backoff(attempt, ct);
            }
        }
    }

    private static bool Transient(HttpRequestException e) =>
        e.StatusCode >= HttpStatusCode.InternalServerError
        || e.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
        || e.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded
            or HttpRequestError.NameResolutionError;

    private static Task Backoff(int attempt, CancellationToken token) =>
        Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(400, 601) * (1 << attempt)), token);

    /// <summary>
    /// 从磁盘读取本轮可用的检查点，再选择完整复用、续传或从零开始。
    /// 追加数据前校验服务器版本、总长和返回范围。主地址在写入前失败时尝试同资源的备用地址。
    /// </summary>
    private async Task FetchAttempt(
        Uri[] urls,
        string path,
        string identity,
        long expected,
        bool restart,
        Action<long, long?, Recovery, double> report,
        CancellationToken ct,
        MediaByteRange? slice,
        bool recheck,
        Action<string>? waiting
    )
    {
        string meta = path + ".json";
        Checkpoint? saved = null;
        if (File.Exists(meta))
        {
            try
            {
                saved = JsonSerializer.Deserialize<Checkpoint>(
                    await File.ReadAllBytesAsync(meta, ct)
                );
            }
            catch (JsonException) { }
        }
        // 进度条可能早于或晚于磁盘写入。实际续传位置只取本地文件长度。
        var offset = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (saved != null && saved.Version != CheckpointVersion)
        {
            if (!restart)
                throw new RestartRequired("暂存版本无法识别，请确认重下。");
            saved = null;
            offset = 0;
        }
        // 即便 CDN 地址刷新，只要媒体身份、长度和完整摘要一致，就可以直接复用。
        if (
            offset > 0
            && saved?.Identity == identity
            && saved.Length == offset
            && (expected <= 0 || expected == offset)
            && saved.Digest != null
            && await Digest(path, ct) == saved.Digest
        )
        {
            if (!recheck || await StillCurrent(saved))
            {
                report(offset, offset, Recovery.Step, 0);
                return;
            }
            if (!restart)
                throw new RestartRequired("来源片段已变化或无法核对版本，需要重下当前片段。");
            offset = 0;
        }
        if (saved?.Blocks != null)
        {
            if (!restart)
            {
                if (saved.Identity != identity || saved.Length is not long size || saved.ETag == null
                    || expected > 0 && size != expected || slice != null)
                    throw new RestartRequired("分块来源或长度已变化，请确认重下。");
                var source = urls.FirstOrDefault(u => Origin(u) == saved.Origin)
                    ?? throw new RestartRequired("分块来源已变化，无法确认版本，请确认重下。");
                await FetchBlocks(source, path, saved, report, waiting, ct);
                return;
            }
            offset = 0;
        }
        // 身份不符、验证器缺失或已完成文件被改动时，保留现场并交给用户决定是否重下。
        if (
            offset > 0
            && (
                saved?.Identity != identity
                || !EntityTagHeaderValue.TryParse(saved.ETag, out var storedTag) || storedTag.IsWeak
                || saved.Length == null
                || saved.Digest != null
                || offset >= saved.Length
            )
        )
        {
            if (!restart)
                throw new RestartRequired("当前媒体片段无法安全续传，需重新下载此片段。");
            offset = 0;
        }

        // 仅当当前尝试没有改变本地长度时才切换备用节点。写入过数据的失败需重新读取断点。
        foreach (var uri in urls)
        {
            try
            {
                await Request(uri);
                return;
            }
            catch (HttpRequestException e) when ((int?)e.StatusCode is >= 300 and < 400 && uri == urls[^1])
            {
                throw new InvalidOperationException("媒体重定向目标无法验证，请稍后重试。", e);
            }
            catch (HttpRequestException)
                when (uri != urls[^1] && (!File.Exists(path) || new FileInfo(path).Length == offset)
                ) { }
        }
        throw new InvalidOperationException("缺少可用的媒体下载地址。");

        async Task<bool> StillCurrent(Checkpoint point)
        {
            if (point.ETag == null || urls.Length == 0)
                return false;
            var beginning = slice?.Start ?? 0;
            using var probe = await Send(urls[0], new(beginning, beginning), null, ct);
            var response = probe.Response;
            if (response.StatusCode is HttpStatusCode.RequestedRangeNotSatisfiable or HttpStatusCode.PreconditionFailed)
                return false;
            response.EnsureSuccessStatusCode();
            var range = response.Content.Headers.ContentRange;
            return response.StatusCode == HttpStatusCode.PartialContent && range?.Unit == "bytes"
                && range.From == beginning && range.To == beginning
                && point.Origin == Origin(probe.Uri)
                && range.Length == point.EntityLength
                && response.Headers.ETag?.ToString() == point.ETag;
        }

        // Range 从零开始也要实际发送。只有服务器正确返回部分内容后，才能报告字节续传能力。
        async Task Request(Uri uri)
        {
            var requestRange = new RangeHeaderValue(checked((slice?.Start ?? 0) + offset), slice?.End);
            // If-Range 要求相同版本，媒体重定向后仍保留相同的范围验证条件。
            var condition = offset > 0 ? new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(saved!.ETag!)) : null;
            using var lease = await Send(uri, requestRange, condition, ct);
            var res = lease.Response;
            var partial = res.StatusCode == HttpStatusCode.PartialContent;
            var range = res.Content.Headers.ContentRange;
            var entityLength = partial ? range?.Length : res.Content.Headers.ContentLength;
            long? length = slice?.Length ?? entityLength;
            var etag = res.Headers.ETag is { IsWeak: false } strong ? strong.ToString() : null;
            if (
                offset > 0
                && res.StatusCode
                    is HttpStatusCode.OK
                        or HttpStatusCode.PartialContent
                        or HttpStatusCode.RequestedRangeNotSatisfiable
                        or HttpStatusCode.PreconditionFailed
                && (!partial || etag != saved!.ETag || length != saved.Length
                    || saved.EntityLength != entityLength
                    || saved.Origin != Origin(lease.Uri))
            )
            {
                if (!restart)
                    throw new RestartRequired("来源已变化或不再支持续传，需要重下当前片段。");
                offset = 0;
                lease.Dispose();
                await Request(uri);
                return;
            }
            // 先验证响应头，再打开目标文件。起点、终点、总长度和本次响应长度必须相互吻合。
            res.EnsureSuccessStatusCode();
            if (
                (!partial && res.StatusCode != HttpStatusCode.OK)
                || slice.HasValue && !partial
                || length == 0
                || (expected > 0 && expected != length)
                || partial
                    && (
                        range?.Unit != "bytes"
                        || range.From != checked((slice?.Start ?? 0) + offset)
                        || length == null
                        || range.To != (slice?.End ?? length - 1)
                        || range.Length <= range.To
                        || res.Content.Headers.ContentLength is long size && size != length - offset
                    )
            )
                throw new InvalidDataException("媒体响应范围或长度异常，已停止写入。");
            var resume = partial && etag != null && length > 0 ? Recovery.Bytes : Recovery.Restart;
            var checkpoint = new Checkpoint(
                identity,
                resume == Recovery.Bytes ? etag : null,
                length,
                null,
                entityLength,
                Origin(lease.Uri),
                CheckpointVersion
            );
            var ranges = api.Policy.Ranges;
            var blockSize = ranges?.BlockSize ?? 0;
            bool split = false;
            var meter = new RateMeter();
            long position = offset;
            report(offset, length, resume, 0);
            await using (var input = await res.Content.ReadAsStreamAsync(ct))
            await using (
                var file = new FileStream(
                    path,
                    offset == 0 ? FileMode.Create : FileMode.Append,
                    FileAccess.Write,
                    FileShare.Read,
                    131072,
                    true
                )
            )
            {
                if (file.Length != offset)
                    throw new IOException("本地断点已改变。");
                // 传输前先保存不含摘要的检查点。异常退出后可据此核对实际落盘的字节。
                LocalData.Atomic(meta, JsonSerializer.SerializeToUtf8Bytes(checkpoint));
                var buffer = new byte[131072];
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (true)
                {
                    var count = position < blockSize ? (int)Math.Min(buffer.Length, blockSize - position) : buffer.Length;
                    var n = await Read(input, buffer.AsMemory(0, count), timeout, ct);
                    if (n == 0)
                        break;
                    if (position + n > length)
                        throw new InvalidDataException("媒体响应超过声明长度。");
                    await bandwidth.Wait(n, ct);
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                    position += n;
                    meter.Add(n);
                    // 直接复用首块，不额外探测。快速源与主动限速的传输继续沿用同一响应。
                    if (ranges != null && position == blockSize && offset == 0 && !recheck && slice == null
                        && resume == Recovery.Bytes && lease.Uri == uri && bandwidth.MiB == 0
                        && length is long total && ranges.ShouldSplit(total, meter.ElapsedMilliseconds))
                    {
                        split = true;
                        break;
                    }
                    if (meter.ShouldReport)
                    {
                        report(
                            position,
                            length,
                            resume,
                            meter.Speed
                        );
                        meter.Reported();
                    }
                }
                if (!split && (position == 0 || length.HasValue && position != length))
                    throw new HttpRequestException(HttpRequestError.ResponseEnded, "媒体传输不完整。");
                file.Flush(true);
            }
            lease.Dispose();
            if (split)
            {
                var blocks = checkpoint with
                {
                    BlockSize = blockSize,
                    Blocks = new() { [0] = await Digest(path, ct) }
                };
                LocalData.Atomic(meta, JsonSerializer.SerializeToUtf8Bytes(blocks));
                await FetchBlocks(uri, path, blocks, report, waiting, ct);
                return;
            }
            // 完整流已关闭，再计算本地摘要。后续重试合并时可复用此片段，无需重新下载。
            var hash = await Digest(path, ct);
            LocalData.Atomic(
                meta,
                JsonSerializer.SerializeToUtf8Bytes(
                    checkpoint with
                    {
                        Length = position,
                        Digest = hash,
                    }
                )
            );
            report(position, position, Recovery.Step, 0);
        }
    }

    // 网络停滞的超时只涵盖读取等待，写盘、限速和排队独立计时。
    private static async ValueTask<int> Read(Stream input, Memory<byte> buffer,
        CancellationTokenSource timeout, CancellationToken ct)
    {
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        try
        {
            return await input.ReadAsync(buffer, timeout.Token);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException(HttpRequestError.ConnectionError, "等待媒体数据超时。", e);
        }
        catch (IOException e)
        {
            throw new HttpRequestException(HttpRequestError.ResponseEnded, "媒体连接中断。", e);
        }
        finally
        {
            timeout.CancelAfter(Timeout.Infinite);
        }
    }

    // 附件和播放列表沿用解压客户端及大小上限，与媒体共用读超时和主机冷却。
    internal async Task<(byte[] Bytes, Uri FinalUri)> ReadAssetResponse(Uri uri, CancellationToken ct,
        bool redirects = false, TransferPurpose purpose = TransferPurpose.Download)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var lease = await Send(uri, null, null, ct, redirects, purpose);
                lease.Response.EnsureSuccessStatusCode();
                await using var stream = await lease.Response.Content.ReadAsStreamAsync(ct);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var bytes = new MemoryStream();
                var buffer = new byte[32768];
                int read;
                while ((read = await Read(stream, buffer, deadline, ct)) > 0)
                {
                    if (bytes.Length + read > 16 * 1024 * 1024)
                        throw new InvalidDataException("站点返回的附件超过大小限制。");
                    await bandwidth.Wait(read, ct);
                    bytes.Write(buffer, 0, read);
                }
                return (bytes.ToArray(), lease.Uri);
            }
            catch (HttpRequestException e)
                when (attempt < api.Policy.NetworkRetries && !ct.IsCancellationRequested && Transient(e))
            {
                await Backoff(attempt, ct);
            }
        }
    }

    private async Task<MediaResponse> Send(Uri uri, RangeHeaderValue? range,
        RangeConditionHeaderValue? condition, CancellationToken ct, bool redirects = true,
        TransferPurpose purpose = TransferPurpose.Download)
    {
        var client = range == null ? api.Client : api.MediaClient;
        for (var hops = 0; ; hops++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Range = range;
            request.Headers.IfRange = condition;
            if (range != null)
                request.Headers.AcceptEncoding.ParseAdd("identity");
            var slot = await AcquireHost(uri.Host, ct, purpose);
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
            {
                slot.Dispose();
                throw new HttpRequestException(HttpRequestError.ConnectionError, "连接媒体服务器超时。", e);
            }
            catch
            {
                slot.Dispose();
                throw;
            }
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                CoolDown(uri.Host, response);
            if (range != null && response.IsSuccessStatusCode
                && response.Content.Headers.ContentEncoding.Any(v => !v.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            {
                response.Dispose();
                slot.Dispose();
                throw new InvalidDataException("媒体字节编码与请求不符。");
            }
            if (!redirects || (int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
                return new MediaResponse(response, slot, uri);
            using (slot)
            using (response)
            {
                if (hops >= 4 || response.Headers.Location == null)
                    throw new HttpRequestException("媒体重定向未提供有效目标。", null, response.StatusCode);
                var target = new Uri(uri, response.Headers.Location);
                uri = BiliApi.TryAsset(target.AbsoluteUri)
                    ?? throw new HttpRequestException("媒体重定向目标不受支持。", null, response.StatusCode);
            }
        }
    }
}
