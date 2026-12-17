using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace VideoDownload.Providers.Bilibili;

public readonly record struct MediaByteRange(long Start, long Length)
{
    public long End => checked(Start + (Length - 1));
}

/// <summary>
/// B 站的 HTTP 文件传输实现。完整片段以本地摘要复核，半成品必须再向服务器确认版本。
/// 断点只保存媒体身份、长度、强 ETag 和完成摘要，不持久化带时效的 CDN 地址。
/// </summary>
public sealed class BiliTransfer(BiliApi api, Bandwidth bandwidth)
{
    /// <summary>
    /// Digest 仅在流写入完毕且文件已刷盘后生成。长度相等但没有完成摘要时，不能直接作为合并输入。
    /// </summary>
    private record Checkpoint(string Identity, string? ETag, long? Length, string? Digest, long? EntityLength = null);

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
        bool recheck = false
    )
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // 自动重试只使用安全断点。用户授权的重下仅覆盖第一次尝试。
                await FetchAttempt(urls, path, identity, expected, restart && attempt == 0, report, ct, slice, recheck);
                return;
            }
            catch (HttpRequestException e) when (attempt < 2 && !ct.IsCancellationRequested
                && (e.StatusCode >= HttpStatusCode.InternalServerError
                    || e.StatusCode == HttpStatusCode.RequestTimeout
                    || e.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded
                        or HttpRequestError.NameResolutionError))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(350 * (attempt + 1)), ct);
            }
        }
    }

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
        bool recheck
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
            if (!recheck || await StillCurrent(saved, offset))
            {
                report(offset, offset, Recovery.Step, 0);
                return;
            }
            if (!restart)
                throw new RestartRequired("来源片段已变化或无法核对版本，需要重下当前片段。");
            offset = 0;
        }
        // 身份不符、验证器缺失或已完成文件被改动时，保留现场并交给用户决定是否重下。
        if (
            offset > 0
            && (
                saved?.Identity != identity
                || saved.ETag == null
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
            catch (HttpRequestException)
                when (uri != urls[^1] && (!File.Exists(path) || new FileInfo(path).Length == offset)
                ) { }
        }
        throw new InvalidOperationException("缺少可用的媒体下载地址。");

        async Task<bool> StillCurrent(Checkpoint point, long count)
        {
            if (point.ETag == null || urls.Length == 0)
                return false;
            var beginning = slice?.Start ?? 0;
            using var response = await Send(urls[0], new(beginning, beginning), null, ct);
            if (response.StatusCode is HttpStatusCode.RequestedRangeNotSatisfiable or HttpStatusCode.PreconditionFailed)
                return false;
            response.EnsureSuccessStatusCode();
            var range = response.Content.Headers.ContentRange;
            return response.StatusCode == HttpStatusCode.PartialContent && range?.Unit == "bytes"
                && range.From == beginning && range.To == beginning
                && range.Length == (point.EntityLength ?? count)
                && response.Headers.ETag?.ToString() == point.ETag;
        }

        // Range 从零开始也要实际发送。只有服务器正确返回部分内容后，才能报告字节续传能力。
        async Task Request(Uri uri)
        {
            var requestRange = new RangeHeaderValue(checked((slice?.Start ?? 0) + offset), slice?.End);
            // If-Range 要求相同版本，媒体重定向后仍保留相同的范围验证条件。
            var condition = offset > 0 ? new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(saved!.ETag!)) : null;
            using var res = await Send(uri, requestRange, condition, ct);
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
                    || saved.EntityLength.HasValue && saved.EntityLength != entityLength)
            )
            {
                if (!restart)
                    throw new RestartRequired("来源已变化或不再支持续传，需要重下当前片段。");
                offset = 0;
                res.Dispose();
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
                entityLength
            );
            var clock = Stopwatch.StartNew();
            long position = offset,
                last = offset;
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
                    // 只限制单次网络读取等待时间。带宽限速引起的主动等待不消耗网络超时预算。
                    timeout.CancelAfter(TimeSpan.FromSeconds(35));
                    int n;
                    try
                    {
                        n = await input.ReadAsync(buffer.AsMemory(), timeout.Token);
                    }
                    catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
                    {
                        throw new HttpRequestException(HttpRequestError.ConnectionError, "等待媒体数据超时。", e);
                    }
                    catch (IOException e)
                    {
                        throw new HttpRequestException(HttpRequestError.ResponseEnded, "媒体连接中断。", e);
                    }
                    timeout.CancelAfter(Timeout.Infinite);
                    if (n == 0)
                        break;
                    if (position + n > length)
                        throw new InvalidDataException("媒体响应超过声明长度。");
                    await bandwidth.Wait(n, ct);
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                    position += n;
                    if (clock.ElapsedMilliseconds >= 250)
                    {
                        report(
                            position,
                            length,
                            resume,
                            (position - last) / clock.Elapsed.TotalSeconds
                        );
                        last = position;
                        clock.Restart();
                    }
                }
                if (position == 0 || length.HasValue && position != length)
                    throw new HttpRequestException(HttpRequestError.ResponseEnded, "媒体传输不完整。");
                file.Flush(true);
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

    private async Task<HttpResponseMessage> Send(Uri uri, RangeHeaderValue range,
        RangeConditionHeaderValue? condition, CancellationToken ct)
    {
        for (var hops = 0; ; hops++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Range = range;
            request.Headers.IfRange = condition;
            request.Headers.AcceptEncoding.ParseAdd("identity");
            HttpResponseMessage response;
            try
            {
                response = await api.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw new HttpRequestException(HttpRequestError.ConnectionError, "连接媒体服务器超时。", e);
            }
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
                return response;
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
