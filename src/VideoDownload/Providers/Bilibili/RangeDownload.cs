using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using VideoDownload.Infrastructure.Network;

namespace VideoDownload.Providers.Bilibili;

public sealed partial class BiliTransfer
{
    private sealed class MediaResponse(HttpResponseMessage response, IDisposable slot, Uri uri) : IDisposable
    {
        public HttpResponseMessage Response => response;
        public Uri Uri => uri;
        public void Dispose()
        {
            response.Dispose();
            slot.Dispose();
        }
    }

    private readonly Dictionary<string, DateTimeOffset> cooldown = new();

    private void CoolDown(string host, HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        if (retry == null && response.StatusCode != HttpStatusCode.TooManyRequests)
            return;
        var duration = retry?.Delta ?? TimeSpan.FromSeconds(5);
        var now = DateTimeOffset.UtcNow;
        var until = retry?.Date ?? (duration > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + duration);
        lock (cooldown)
            if (until > cooldown.GetValueOrDefault(host))
                cooldown[host] = until;
    }

    private async Task<IDisposable> AcquireHost(string host, CancellationToken token, TransferPurpose purpose)
    {
        while (true)
        {
            TimeSpan delay;
            lock (cooldown)
                delay = cooldown.GetValueOrDefault(host) - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.FromSeconds(15))
                throw new InvalidOperationException("媒体服务器暂时限流，请稍后重试。");
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, token);
            var slot = await bandwidth.Acquire(host, token, purpose);
            // 排队期间可能出现新的 Retry-After，复查时释放响应配额再等待。
            lock (cooldown)
            {
                if (cooldown.GetValueOrDefault(host) <= DateTimeOffset.UtcNow)
                {
                    cooldown.Remove(host);
                    return slot;
                }
            }
            slot.Dispose();
        }
    }

    // 只保存来源的摘要。刷新签名后仍须匹配同一主机、路径、稳定媒体引用和强校验值。
    private static string Origin(Uri uri) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.GetLeftPart(UriPartial.Path))));

    private async Task FetchBlocks(Uri uri, string path, Checkpoint point,
        Action<long, long?, Recovery, double> report, Action<string>? waiting, CancellationToken ct)
    {
        var size = point.Length!.Value;
        var blocks = point.Blocks!;
        // 关闭并行后仍按原布局逐块补齐，不能把稀疏文件当作连续字节。
        var blockSize = point.BlockSize.GetValueOrDefault();
        if (blockSize <= 0 || size <= blockSize
            || !EntityTagHeaderValue.TryParse(point.ETag, out var tag) || tag.IsWeak)
            throw new RestartRequired("分块记录无效，请确认重下。");
        var condition = new RangeConditionHeaderValue(tag);
        var meta = path + ".json";
        var meter = new RateMeter();
        var sync = new object();
        long received = 0;
        storage.CheckDirectory(Path.GetDirectoryName(path)!,
            Math.Max(0, size - (File.Exists(path) ? new FileInfo(path).Length : 0)));
        // 分块共享一个随机写入文件。只有清单中已刷盘且摘要匹配的范围有效，文件长度不能证明完成。
        using (var file = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.Read, FileOptions.Asynchronous | FileOptions.RandomAccess))
        {
            int Length(long start) => (int)Math.Min(blockSize, size - start);
            var verified = new HashSet<long>();
            var buffer = new byte[131072];
            foreach (var (start, hash) in blocks.ToArray())
            {
                if (start < 0 || start >= size || start % blockSize != 0)
                    throw new RestartRequired("分块范围无效，请确认重下。");
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                int count = 0;
                while (count < Length(start))
                {
                    var n = await RandomAccess.ReadAsync(file,
                        buffer.AsMemory(0, Math.Min(buffer.Length, Length(start) - count)), start + count, ct);
                    if (n == 0)
                        break;
                    digest.AppendData(buffer, 0, n);
                    count += n;
                }
                if (count == Length(start) && Convert.ToHexString(digest.GetHashAndReset()) == hash)
                {
                    verified.Add(start);
                    received += count;
                }
                else
                    blocks.Remove(start);
            }
            report(received, size, Recovery.Segment, 0);
            IEnumerable<long> Missing()
            {
                for (long start = 0; start < size; start = checked(start + blockSize))
                    if (!verified.Contains(start))
                        yield return start;
            }

            int consecutiveFailures = 0;
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Parallelism(api.Policy.Ranges?.Connections ?? 1),
                CancellationToken = ct
            };
            await Parallel.ForEachAsync(Missing(), options, async (start, token) =>
            {
                var credited = 0;
                void Advance(int count)
                {
                    lock (sync)
                    {
                        // 同一范围重传的前缀单独计费，进度与有效速度只增加一次。
                        if (count <= credited)
                            return;
                        received += count - credited;
                        meter.Add(count - credited);
                        credited = count;
                        if (meter.ShouldReport)
                        {
                            report(received, size, Recovery.Segment, meter.Speed);
                            meter.Reported();
                        }
                    }
                }

                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        await DownloadBlock(start, token, Advance);
                        return;
                    }
                    catch (HttpRequestException error) when (!token.IsCancellationRequested && Transient(error))
                    {
                        lock (sync)
                        {
                            if (++consecutiveFailures >= 6 || attempt >= api.Policy.NetworkRetries)
                                throw new IOException("分块重试次数已用尽，请检查网络后继续。", error);
                            waiting?.Invoke($"分块传输中断，准备第 {attempt + 1} 次重试");
                        }
                        await Backoff(attempt, token);
                    }
                }
            });
            if (received != size || RandomAccess.GetLength(file) != size)
                throw new RestartRequired("分块文件长度异常，请确认重下。");

            async Task DownloadBlock(long start, CancellationToken token, Action<int> advance)
            {
                var end = start + Length(start) - 1;
                using var lease = await Send(uri, new(start, end), condition, token);
                var response = lease.Response;
                if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.PreconditionFailed
                    or HttpStatusCode.RequestedRangeNotSatisfiable)
                    throw new RestartRequired("媒体版本或范围已变化，请确认重下。");
                response.EnsureSuccessStatusCode();
                var range = response.Content.Headers.ContentRange;
                if (lease.Uri != uri || response.Headers.ETag?.ToString() != point.ETag
                    || response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes"
                    || range.From != start || range.To != end || range.Length != size
                    || response.Content.Headers.ContentLength is long length && length != Length(start))
                    throw new RestartRequired("服务器返回的分块与原始版本不符，请确认重下。");

                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var bytes = new byte[131072];
                await using var input = await response.Content.ReadAsStreamAsync(token);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                long position = start;
                while (true)
                {
                    var n = await Read(input, bytes, deadline, token);
                    if (n == 0)
                        break;
                    if (n > end + 1 - position)
                        throw new InvalidDataException("分块超过约定范围。");
                    await bandwidth.Wait(n, token);
                    await RandomAccess.WriteAsync(file, bytes.AsMemory(0, n), position, token);
                    position += n;
                    digest.AppendData(bytes, 0, n);
                    advance((int)(position - start));
                }
                if (position != end + 1)
                    throw new HttpRequestException(HttpRequestError.ResponseEnded, "分块传输不完整。");
                lease.Dispose();
                RandomAccess.FlushToDisk(file);
                lock (sync)
                {
                    consecutiveFailures = 0;
                    blocks.Add(start, Convert.ToHexString(digest.GetHashAndReset()));
                    LocalData.Atomic(meta, JsonSerializer.SerializeToUtf8Bytes(point));
                }
            }
        }
        var complete = point with { Blocks = null, Digest = await Digest(path, ct) };
        LocalData.Atomic(meta, JsonSerializer.SerializeToUtf8Bytes(complete));
        report(size, size, Recovery.Step, 0);
    }

    internal sealed class RateMeter
    {
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly Queue<(double At, long Bytes)> samples = new([(0, 0)]);
        private long total;
        private double last;
        public long ElapsedMilliseconds => clock.ElapsedMilliseconds;
        public bool ShouldReport => clock.Elapsed.TotalSeconds - last >= 0.25;
        public void Add(long bytes) => total += bytes;
        public double Speed
        {
            get
            {
                var seconds = clock.Elapsed.TotalSeconds - samples.Peek().At;
                return seconds < 0.25 ? 0 : (total - samples.Peek().Bytes) / seconds;
            }
        }
        public void Reported()
        {
            last = clock.Elapsed.TotalSeconds;
            samples.Enqueue((last, total));
            while (samples.Count > 1 && last - samples.Peek().At > 5)
                samples.Dequeue();
        }
    }
}
