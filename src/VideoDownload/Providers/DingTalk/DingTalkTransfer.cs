using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Providers.Vimeo;

namespace VideoDownload.Providers.DingTalk;

// 清单解析复用既有 HLS 子集，连接、版本证据和刷新范围由钉钉策略限定。
public sealed class DingTalkTransfer(ITransferBudget budget, HttpMessageHandler handler,
    Func<int> concurrency) : IDisposable
{
    private readonly HttpClient http = new(handler) { Timeout = Timeout.InfiniteTimeSpan };
    public void Dispose() => http.Dispose();

    internal sealed class Expired() : Exception("钉钉播放地址已过期或无权访问，请重新核对。");
    private static RestartRequired Changed() => new("身份、录像版本或本地分片无法复核，请确认重新下载此文件。");
    private static InvalidDataException Bad() => new("钉钉录像清单、时长或媒体分片无效。");

    internal static bool Allowed(Uri uri) => uri is
    {
        IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true,
        UserInfo.Length: 0, Fragment.Length: 0, HostNameType: UriHostNameType.Dns
    } &&
        (uri.IdnHost.EndsWith(".dingtalk.com", StringComparison.Ordinal)
         || uri.IdnHost.EndsWith(".alicdn.com", StringComparison.Ordinal)
         || uri.IdnHost.EndsWith(".aliyuncs.com", StringComparison.Ordinal));

    internal static bool IsPlaylist(Uri? uri) => uri != null && Allowed(uri)
        && uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

    private async Task<(Uri Address, string? Version)> Read(Part part, Stream sink, int limit,
        TransferPurpose purpose, string? prior, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (sink.CanSeek) { sink.Position = 0; sink.SetLength(0); }
                var address = part.Address;
                for (int hop = 0; hop <= 3; hop++)
                {
                    if (purpose == TransferPurpose.Metadata && prior == null ? !IsPlaylist(address) : !Allowed(address))
                        throw Bad();
                    using var lease = await budget.Acquire(address.IdnHost, ct, purpose);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(30));
                    using var request = new HttpRequestMessage(HttpMethod.Get, address);
                    if (part.Length is long size) request.Headers.Range = new(part.Start, checked(part.Start + size - 1));
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                    if ((int)response.StatusCode is 301 or 302 or 307 or 308)
                    {
                        if (response.Headers.Location is not { } target ||
                            !Uri.TryCreate(address, target, out var next)) throw Bad();
                        address = next;
                        continue;
                    }
                    if ((int)response.StatusCode is 401 or 403 or 410) throw new Expired();
                    if ((int)response.StatusCode is 408 or >= 500) throw new HttpRequestException();
                    if ((int)response.StatusCode == 429) throw new InvalidOperationException("此录像请求过于频繁，请稍后重试。");
                    var headers = response.Content.Headers;
                    if (headers.ContentEncoding.Count != 0 || headers.ContentLength > limit) throw Bad();
                    if (part.Length is { } length ?
                        response.StatusCode != HttpStatusCode.PartialContent || headers.ContentLength != length
                        || headers.ContentRange is not { Unit: "bytes", Length: > 0 } range
                        || range.From != part.Start || range.To != part.Start + length - 1 || range.To >= range.Length :
                        response.StatusCode != HttpStatusCode.OK) throw Bad();
                    string? tag = response.Headers.ETag is { IsWeak: false, Tag: not "*" } etag
                        ? DingLink.Hash(JsonSerializer.Serialize(new
                        {
                            address.IdnHost,
                            address.AbsolutePath,
                            etag.Tag,
                            headers.ContentLength,
                            headers.ContentRange?.Length
                        })) : null;
                    if (prior != null)
                    {
                        if (prior != tag) throw Changed();
                        return (address, tag);
                    }
                    await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
                    var buffer = new byte[65536];
                    long received = 0;
                    while (true)
                    {
                        deadline.CancelAfter(TimeSpan.FromSeconds(30));
                        int n = await input.ReadAsync(buffer, deadline.Token);
                        if (n == 0) break;
                        await budget.Wait(n, ct);
                        if ((received += n) > limit) throw Bad();
                        await sink.WriteAsync(buffer.AsMemory(0, n), ct);
                    }
                    if (received == 0 || headers.ContentLength is long expected && received != expected)
                        throw new HttpRequestException();
                    return (address, tag);
                }
                throw Bad();
            }
            catch (Exception e) when (!ct.IsCancellationRequested &&
                e is HttpRequestException or HttpIOException or OperationCanceledException)
            {
                if (attempt == 2) throw new HttpRequestException("钉钉媒体请求失败，请稍后重试。");
                await Task.Delay(TimeSpan.FromSeconds(2 << attempt), ct);
            }
        }
    }

    internal async Task<Manifest> Plan(DingVideo video, CancellationToken ct)
    {
        async Task<(Uri Address, string Content)> Text(Uri uri)
        {
            using var sink = new MemoryStream();
            var response = await Read(new(uri, 0), sink, 2 << 20, TransferPurpose.Metadata, null, ct);
            return (response.Address, new UTF8Encoding(false, true).GetString(sink.ToArray()));
        }
        try
        {
            var (url, text) = await Text(video.Playlist!);
            var (width, height) = text.Contains("#EXT-X-STREAM-INF:", StringComparison.Ordinal)
                ? Manifest.AvcSize(text, 0) : (0, 0);
            var plan = await Manifest.Hls(url, text, Text, width, height);
            if (!double.IsFinite(video.Seconds) || video.Seconds < 0 || video.Bytes is <= 0) throw Bad();
            plan.Check(video.Seconds > 0 ? video.Seconds : (double)plan.Picture.Seconds);
            if (plan.Inputs.Any(x => x.Init != null && !Allowed(x.Init.Address)
                || x.Parts.Any(p => !Allowed(p.Address)))) throw Bad();
            return plan;
        }
        catch (Exception e) when (e is ArgumentException or FormatException or OverflowException) { throw Bad(); }
    }

    private sealed record Saved(string Version, string? Tag, long Length, string Digest);

    private static async Task<string> Verify(FileStream file, bool fragmented, bool init, CancellationToken ct)
    {
        file.Position = 0;
        var head = new byte[fragmented ? 12 : 377];
        if (file.Length < head.Length) throw Bad();
        await file.ReadExactlyAsync(head, ct);
        if (!fragmented ? file.Length % 188 != 0 || head[0] != 0x47 || head[188] != 0x47 || head[376] != 0x47 :
            init ? !head.AsSpan(4, 4).SequenceEqual("ftyp"u8) :
            Encoding.ASCII.GetString(head, 4, 4) is not ("moof" or "styp" or "sidx")) throw Bad();
        file.Position = 0;
        return Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
    }

    internal async Task<(string[] Files, bool Resumable)> Fetch(Manifest plan, string key, string owner, string work, bool restart,
        IProgress<Transfer> progress, Action check, CancellationToken ct)
    {
        static object Fingerprint(Part p) => new { p.Address.IdnHost, p.Address.AbsolutePath, p.Duration, p.Start, p.Length };
        var version = DingLink.Hash(JsonSerializer.Serialize(new
        {
            key,
            owner,
            plan.Width,
            plan.Height,
            Tracks = plan.Inputs.Select(i => new
            {
                i.Sequence,
                Init = i.Init == null ? null : Fingerprint(i.Init),
                Parts = i.Parts.Select(Fingerprint)
            })
        }));
        var paths = new List<string>();
        var dir = Path.Combine(work, "ding");
        Directory.CreateDirectory(dir);
        var marker = Path.Combine(dir, "version");
        if (!restart && Directory.EnumerateFileSystemEntries(dir).Any()
            && (!File.Exists(marker) || await File.ReadAllTextAsync(marker, ct) != version)) throw Changed();
        if (restart)
            foreach (var existing in Directory.EnumerateFiles(dir, "track-*")) File.Delete(existing);
        LocalData.Atomic(marker, Encoding.UTF8.GetBytes(version));
        long bytes = 0;
        bool resumable = true;
        foreach (var track in plan.Inputs)
        {
            string prefix = $"track-{paths.Count}-";
            var list = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:7\n")
                .AppendLine($"#EXT-X-TARGETDURATION:{Math.Ceiling(track.Parts.Max(p => p.Duration))}")
                .AppendLine($"#EXT-X-MEDIA-SEQUENCE:{track.Sequence}");
            if (track.Init is { } init)
                list.AppendLine($"#EXT-X-MAP:URI=\"{await Save(init, "init.mp4", ct)}\"");
            var names = new string[track.Parts.Count];
            await Parallel.ForAsync(0, names.Length, new ParallelOptions
            {
                CancellationToken = ct,
                MaxDegreeOfParallelism = Math.Clamp(concurrency(), 1, 2)
            }, async (i, token) =>
            {
                names[i] = await Save(track.Parts[i], $"{i}." + (track.Init == null ? "ts" : "m4s"), token);
            });
            for (int i = 0; i < names.Length; i++)
                list.Append("#EXTINF:").Append(track.Parts[i].Duration.ToString(CultureInfo.InvariantCulture))
                    .AppendLine(",").AppendLine(names[i]);
            var local = Path.Combine(dir, prefix + "local.m3u8");
            await File.WriteAllTextAsync(local, list.AppendLine("#EXT-X-ENDLIST").ToString(), ct);
            paths.Add(local);

            async Task<string> Save(Part part, string suffix, CancellationToken token)
            {
                check();
                var name = prefix + suffix;
                var path = Path.Combine(dir, name);
                var meta = path + ".json";
                Saved saved;
                if (File.Exists(meta))
                {
                    try { saved = JsonSerializer.Deserialize<Saved>(await File.ReadAllBytesAsync(meta, token)) ?? throw Changed(); }
                    catch (JsonException) { throw Changed(); }
                    if (saved.Version != version || saved.Tag == null || !File.Exists(path)) throw Changed();
                    await using var stream = File.OpenRead(path);
                    if (stream.Length != saved.Length ||
                        Convert.ToHexString(await SHA256.HashDataAsync(stream, token)) != saved.Digest) throw Changed();
                    await Read(part, Stream.Null, 64 << 20, TransferPurpose.Metadata, saved.Tag, token);
                }
                else
                {
                    if (File.Exists(path)) throw Changed();
                    var pending = path + ".part";
                    await using (var stream = File.Create(pending))
                    {
                        var response = await Read(part, stream, 64 << 20, TransferPurpose.Download, null, token);
                        saved = new(version, response.Version, stream.Length,
                            await Verify(stream, track.Init != null, part == track.Init, token));
                    }
                    check();
                    File.Move(pending, path);
                    LocalData.Atomic(meta, JsonSerializer.SerializeToUtf8Bytes(saved));
                }
                lock (list)
                {
                    bytes += saved.Length;
                    resumable &= saved.Tag != null;
                    progress.Report(new("正在下载钉钉录像", bytes, Recovery: resumable ? Recovery.Segment : Recovery.Restart));
                }
                return name;
            }
        }
        return (paths.ToArray(), resumable);
    }
}
