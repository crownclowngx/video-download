using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using VideoDownload.Infrastructure.Network;

namespace VideoDownload.Providers.YouTube;

public sealed class YouTubeTransfer(ITransferBudget budget, HttpMessageHandler handler,
    Func<int>? rangeLimit = null) : IDisposable
{
    private readonly HttpClient http = new(handler) { Timeout = Timeout.InfiniteTimeSpan };
    public void Dispose() => http.Dispose();

    public static YouTubeTransfer Create(ITransferBudget budget, Func<int>? rangeLimit = null) =>
        new(budget, LocalProxy.For(YouTubeBrowser.Home) is { } proxy
            ? new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false,
                Proxy = new WebProxy(proxy), MaxResponseDrainSize = 0, ConnectTimeout = TimeSpan.FromSeconds(12) }
            : new PublicMediaHandler(), rangeLimit);

    private const int Block = 512 * 1024;
    private sealed record Checkpoint(string Version, string? Tag, List<string?> Hashes);
    private sealed class Expired : Exception;
    private sealed class Interrupted(bool shortRead) : Exception
    {
        public bool ShortRead => shortRead;
    }
    private static RestartRequired Changed() => new("轨道版本或暂存数据已变化，请确认重新下载音视频。");

    private static async Task<Checkpoint> ReadCheckpoint(string path, CancellationToken ct)
    {
        try
        {
            return JsonSerializer.Deserialize<Checkpoint>(await File.ReadAllBytesAsync(path, ct)) ?? throw Changed();
        }
        catch (JsonException) { throw Changed(); }
    }

    // 两轨的断点都以同一组合版本开头。这里只用于在最新候选中定位，不能代替 Open 的完整校验。
    internal static async Task<string?> SavedVersion(string work, CancellationToken ct)
    {
        var path = Path.Combine(work, "picture.mp4.json");
        if (!File.Exists(path)) return null;
        var point = await ReadCheckpoint(path, ct);
        return point.Version?.Split(':')[0];
    }

    internal async Task<string[]> Fetch(string work, Pair initial, Func<long, Task<Pair>> refresh, bool restart,
        IProgress<Transfer> progress, CancellationToken ct)
    {
        var paths = new[] { Path.Combine(work, "picture.mp4"), Path.Combine(work, "sound.m4a") };
        if (restart)
            foreach (var path in paths)
            {
                File.Delete(path);
                File.Delete(path + ".json");
            }
        var parallel = Math.Clamp(rangeLimit?.Invoke() ?? 2, 1, 4);
        var pair = initial;
        var clock = Stopwatch.StartNew();
        var meter = new object();
        bool networkRefreshed = false;
        long transferred = 0, lastReport = -100;
        for (var attempt = 0; ; attempt++)
        {
            long verified = 0;
            try
            {
                using var video = await Open(pair.Video, paths[0], ct);
                using var audio = await Open(pair.Audio, paths[1], ct);
                long received = verified = video.Verified + audio.Verified;
                progress.Report(new("下载分轨", verified, initial.Bytes, Recovery.Bytes));
                var options = new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct };
                await Parallel.ForEachAsync(Parts(video, audio, networkRefreshed ? 1 : 4), options, async (part, token) =>
                {
                    var (target, index, length) = part;
                    using var owner = System.Buffers.MemoryPool<byte>.Shared.Rent(length);
                    var buffer = owner.Memory[..length];
                    int reported = 0;
                    long start = (long)index * Block;
                    var tag = await ReadBlock(target, start, buffer, (offset, n) =>
                    {
                        lock (meter)
                        {
                            transferred += n;
                            // 同一范围重试时只累计新增进度，限速与速率仍按实际流量计算。
                            received += Math.Max(0, offset - reported);
                            reported = Math.Max(reported, offset);
                            token.ThrowIfCancellationRequested();
                            if (received < initial.Bytes && clock.ElapsedMilliseconds - lastReport < 100) return;
                            lastReport = clock.ElapsedMilliseconds;
                            progress.Report(new("下载分轨", received, initial.Bytes, Recovery.Bytes,
                                transferred / Math.Max(.1, clock.Elapsed.TotalSeconds)));
                        }
                    }, token);
                    await target.Commit(index, buffer, tag, token);
                    Interlocked.Add(ref verified, length);
                });
                return paths;
            }
            catch (Exception error) when (error is Expired or Interrupted)
            {
                ct.ThrowIfCancellationRequested();
                // 所有并发响应均已释放。排除在途字节，只保留原子登记成功的进度。
                progress.Report(new("已保留下载断点", verified, initial.Bytes, Recovery.Bytes));
                if (error is Interrupted interrupted)
                {
                    if (networkRefreshed || attempt >= 2)
                    {
                        if (interrupted.ShortRead)
                            throw new InvalidDataException("播放分段多次中断，已保留断点，请稍后重试。");
                        throw new HttpRequestException();
                    }
                    networkRefreshed = true;
                }
                else if (attempt >= 2)
                    throw new InvalidDataException("播放地址已过期或访问受限，已保留断点，请稍后重试。");
                pair = await refresh(verified);
                if (initial.Version != pair.Version)
                    throw Changed();
            }
        }

        async Task<TrackFile> Open(Track track, string path, CancellationToken token)
        {
            var identity = initial.Version + ":" + track.Fingerprint;
            var point = new Checkpoint(identity, null, []);
            if (File.Exists(path + ".json"))
            {
                point = await ReadCheckpoint(path + ".json", token);
                if (point.Version != identity || point.Hashes == null || !File.Exists(path))
                    throw Changed();
            }
            else if (File.Exists(path) && new FileInfo(path).Length != 0)
                throw Changed();

            var target = new TrackFile(track, path, point);
            try
            {
                await target.Verify(token);
                if (!File.Exists(path + ".json"))
                    LocalData.Atomic(path + ".json", JsonSerializer.SerializeToUtf8Bytes(point));
                return target;
            }
            catch { target.Dispose(); throw; }
        }
    }

    // 音视频轮流领取同一组并发槽。断点仍按 512 KiB 校验，连续缺块合并为最多 2 MiB 的请求。
    private sealed record Part(TrackFile Target, int Index, int Length);
    private static IEnumerable<Part> Parts(TrackFile video, TrackFile audio, int blocksPerRequest)
    {
        using var v = video.Missing(blocksPerRequest).GetEnumerator();
        using var a = audio.Missing(blocksPerRequest).GetEnumerator();
        while (v.MoveNext())
        {
            yield return v.Current;
            if (a.MoveNext()) yield return a.Current;
        }
        while (a.MoveNext()) yield return a.Current;
    }

    private sealed class TrackFile(Track track, string path, Checkpoint checkpoint) : IDisposable
    {
        private readonly Microsoft.Win32.SafeHandles.SafeFileHandle handle = File.OpenHandle(path,
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, FileOptions.Asynchronous | FileOptions.RandomAccess);
        private readonly object sync = new();
        private Checkpoint point = checkpoint;
        private string?[] original = [];
        public Track Track => track;
        // 仅本轮传输复用通过完整响应校验的地址。刷新播放轨时随 TrackFile 丢弃。
        public volatile Uri Address = track.Source.Address;
        public long Verified { get; private set; }
        public void Dispose() => handle.Dispose();

        public async Task Verify(CancellationToken ct)
        {
            original = point.Hashes.ToArray();
            var buffer = new byte[Block];
            long end = 0;
            for (int i = 0; i < original.Length; i++)
            {
                long start = (long)i * Block;
                if (start >= track.Size) throw Changed();
                if (original[i] is not { } digest) continue;
                int count = (int)Math.Min(Block, track.Size - start);
                for (int offset = 0; offset < count;)
                {
                    var n = await RandomAccess.ReadAsync(handle, buffer.AsMemory(offset, count - offset), start + offset, ct);
                    if (n == 0) throw Changed();
                    offset += n;
                }
                if (Hash(buffer.AsSpan(0, count)) != digest) throw Changed();
                Verified += count;
                end = start + count;
            }
            // 未登记的尾部可以丢弃。中间空洞必须按清单补齐。
            RandomAccess.SetLength(handle, end);
        }

        public IEnumerable<Part> Missing(int blocksPerRequest)
        {
            bool MissingAt(int i) => i >= original.Length || original[i] == null;
            for (int i = 0; (long)i * Block < track.Size;)
            {
                if (!MissingAt(i)) { i++; continue; }
                int first = i++;
                while (first > 0 && i - first < blocksPerRequest && (long)i * Block < track.Size && MissingAt(i)) i++;
                yield return new(this, first, (int)Math.Min((i - first) * Block, track.Size - (long)first * Block));
            }
        }

        public async Task Commit(int index, ReadOnlyMemory<byte> bytes, string? tag, CancellationToken ct)
        {
            var hashes = new List<string>();
            for (int i = 0; i < bytes.Length; i += Block)
                hashes.Add(Hash(bytes.Span.Slice(i, Math.Min(Block, bytes.Length - i))));
            await RandomAccess.WriteAsync(handle, bytes, (long)index * Block, ct);
            lock (sync)
            {
                ct.ThrowIfCancellationRequested();
                if (point.Hashes.Count != 0 && point.Tag != tag) throw Changed();
                point = point with { Tag = tag };
                foreach (var digest in hashes)
                {
                    while (point.Hashes.Count <= index) point.Hashes.Add(null);
                    point.Hashes[index++] = digest;
                }
                LocalData.Atomic(path + ".json", JsonSerializer.SerializeToUtf8Bytes(point));
            }
        }
    }

    private static string Hash(ReadOnlySpan<byte> buffer) =>
        Convert.ToHexString(SHA256.HashData(buffer));

    private async Task<string?> ReadBlock(TrackFile target, long start, Memory<byte> block,
        Action<int, int> report, CancellationToken ct)
    {
        var track = target.Track;
        var address = target.Address;
        int retry = 0, hops = 0;
        while (true)
        {
            try
            {
                using var lease = await budget.Acquire(address.IdnHost, ct);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var end = start + block.Length - 1;
                using var request = new HttpRequestMessage(HttpMethod.Get, address);
                request.Headers.Range = new RangeHeaderValue(start, end);
                if (track.Source.UserAgent is { } agent)
                    request.Headers.TryAddWithoutValidation("User-Agent", agent);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (response.Headers.Location is not { } location
                        || !Uri.TryCreate(address, location, out var next) || !track.SameTrack(next))
                        throw new InvalidDataException("播放跳转目标无效或轨道信息不一致，已保留断点。");
                    if (++hops > 3 || next == address)
                        throw new InvalidDataException("播放服务器重复跳转，已保留断点，请稍后继续。");
                    // 释放本轮响应及主机配额后，重新申请目标主机配额并发送相同的字节范围。
                    address = next;
                    continue;
                }
                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone or HttpStatusCode.Unauthorized)
                    throw new Expired();
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    throw new SitePauseRequired("站点限制了请求频率，请稍后手动继续。");
                if (response.StatusCode == HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500)
                    throw new HttpRequestException();
                var headers = response.Content.Headers;
                var range = headers.ContentRange;
                if (response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes"
                    || range.From != start || range.To != end || range.Length != track.Size
                    || headers.ContentLength != block.Length || headers.ContentEncoding.Count != 0)
                    throw new InvalidDataException($"播放分段范围或长度不符（HTTP {(int)response.StatusCode}），已保留断点。");
                // 版本以站点表示和 lmt 为基础，若响应另有强 ETag 则同时核验，不保存原始头。
                var tag = response.Headers.ETag is { IsWeak: false } etag
                    ? Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(etag.Tag))) : null;

                using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
                int offset = 0;
                while (offset < block.Length)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    int n = await body.ReadAsync(block.Slice(offset, Math.Min(65536, block.Length - offset)), timeout.Token);
                    if (n == 0)
                        throw new EndOfStreamException();
                    await budget.Wait(n, ct);
                    offset += n;
                    report(offset, n);
                }
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                int extra = await body.ReadAsync(new byte[1], timeout.Token);
                if (extra != 0)
                {
                    await budget.Wait(extra, ct);
                    throw new InvalidDataException("播放分段超出预期长度。");
                }
                if (hops > 0) target.Address = address;
                return tag;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                && ex is HttpRequestException or IOException or OperationCanceledException)
            {
                if (retry >= 2)
                    throw new Interrupted(ex is EndOfStreamException);
                await Task.Delay(500 << retry++, ct);
            }
        }
    }
}
