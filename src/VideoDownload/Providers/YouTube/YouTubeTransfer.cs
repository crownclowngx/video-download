using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using VideoDownload.Infrastructure.Network;

namespace VideoDownload.Providers.YouTube;

public sealed class YouTubeTransfer(ITransferBudget budget, HttpMessageHandler handler) : IDisposable
{
    private readonly HttpClient http = new(handler) { Timeout = Timeout.InfiniteTimeSpan };
    public void Dispose() => http.Dispose();

    public static YouTubeTransfer Create(ITransferBudget budget) =>
        new(budget, LocalProxy.For(YouTubeBrowser.Home) is { } proxy
            ? new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false,
                Proxy = new WebProxy(proxy), MaxResponseDrainSize = 0, ConnectTimeout = TimeSpan.FromSeconds(12) }
            : new PublicMediaHandler());

    private const int Block = 512 * 1024;
    private sealed record Checkpoint(string Version, string? Tag, List<string> Hashes);
    private sealed class Expired : Exception;
    private static RestartRequired Changed() => new("轨道版本或暂存数据已变化，请确认重新下载音视频。");

    internal async Task<string[]> Fetch(string work, Pair initial, Func<Task<Pair>> refresh, bool restart,
        IProgress<Transfer> progress, CancellationToken ct)
    {
        var paths = new[] { Path.Combine(work, "picture.mp4"), Path.Combine(work, "sound.m4a") };
        if (restart)
            foreach (var path in paths)
            {
                File.Delete(path);
                File.Delete(path + ".json");
            }
        var pair = initial;
        var clock = Stopwatch.StartNew();
        long transferred = 0;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await FetchTrack(pair.Video, paths[0], 0);
                await FetchTrack(pair.Audio, paths[1], pair.Video.Size);
                return paths;
            }
            catch (Expired)
            {
                if (attempt >= 2)
                    throw new InvalidDataException("播放地址已过期或访问受限，请稍后重新解析。");
                pair = await refresh();
                if (initial.Version != pair.Version)
                    throw Changed();
            }
        }

        async Task FetchTrack(Track track, string path, long previous)
        {
            var statePath = path + ".json";
            var identity = initial.Version + ":" + track.Fingerprint;
            var point = new Checkpoint(identity, null, []);
            if (File.Exists(statePath))
            {
                try
                {
                    point = JsonSerializer.Deserialize<Checkpoint>(await File.ReadAllBytesAsync(statePath, ct))
                        ?? throw Changed();
                }
                catch (JsonException) { throw Changed(); }
                if (point.Version != identity || point.Hashes == null || !File.Exists(path))
                    throw Changed();
            }
            else if (File.Exists(path) && new FileInfo(path).Length != 0)
                throw Changed();

            await using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 65536, true);
            var buffer = new byte[Block];
            foreach (var digest in point.Hashes)
            {
                int count = (int)Math.Min(Block, track.Size - file.Position);
                if (count <= 0 || file.Length - file.Position < count)
                    throw Changed();
                await file.ReadExactlyAsync(buffer.AsMemory(0, count), ct);
                if (Hash(buffer, count) != digest)
                    throw Changed();
            }
            // 上次写入后未原子登记的尾块从未承诺可以复用。
            file.SetLength(file.Position);
            while (file.Position < track.Size)
            {
                int count = (int)Math.Min(Block, track.Size - file.Position);
                var memory = buffer.AsMemory(0, count);
                var start = file.Position;
                var tag = await ReadBlock(track, start, memory, point, (offset, n) =>
                {
                    transferred += n;
                    progress.Report(new("下载分轨", previous + start + offset, initial.Bytes,
                        Recovery.Bytes, transferred / Math.Max(.1, clock.Elapsed.TotalSeconds)));
                }, ct);
                await file.WriteAsync(memory, ct);
                await file.FlushAsync(ct);
                point.Hashes.Add(Hash(buffer, count));
                point = point with { Tag = tag };
                LocalData.Atomic(statePath, JsonSerializer.SerializeToUtf8Bytes(point));
            }
        }
    }

    private static string Hash(byte[] buffer, int count) =>
        Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, count)));

    private async Task<string?> ReadBlock(Track track, long start, Memory<byte> block, Checkpoint point,
        Action<int, int> report, CancellationToken ct)
    {
        for (int retry = 0; ; retry++)
        {
            try
            {
                using var lease = await budget.Acquire(track.Source.Address.IdnHost, ct);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var end = start + block.Length - 1;
                using var request = new HttpRequestMessage(HttpMethod.Get, track.Source.Address);
                request.Headers.Range = new RangeHeaderValue(start, end);
                if (track.Source.UserAgent is { } agent)
                    request.Headers.TryAddWithoutValidation("User-Agent", agent);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone or HttpStatusCode.Unauthorized)
                    throw new Expired();
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    throw new InvalidOperationException("站点限制了请求频率，请稍后手动继续。");
                if ((int)response.StatusCode >= 500)
                    throw new HttpRequestException();
                var headers = response.Content.Headers;
                var range = headers.ContentRange;
                if (response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes"
                    || range.From != start || range.To != end || range.Length != track.Size
                    || headers.ContentLength != block.Length || headers.ContentEncoding.Count != 0)
                    throw new InvalidDataException("服务器未返回准确的分段范围和长度，已停止拼接。");
                // 版本以站点表示和 lmt 为基础，若响应另有强 ETag 则同时核验，不保存原始头。
                var tag = response.Headers.ETag is { IsWeak: false } etag
                    ? Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(etag.Tag))) : null;
                if (point.Hashes.Count != 0 && point.Tag != tag)
                    throw Changed();

                using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
                int offset = 0;
                while (offset < block.Length)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    int n = await body.ReadAsync(block.Slice(offset, Math.Min(65536, block.Length - offset)), timeout.Token);
                    if (n == 0)
                        throw new InvalidDataException("播放分段不完整，请重试。");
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
                return tag;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                && ex is HttpRequestException or IOException or OperationCanceledException)
            {
                if (retry >= 2)
                    throw new InvalidOperationException("读取播放分段失败，请检查网络后重试。");
                await Task.Delay(500 << retry, ct);
            }
        }
    }
}
