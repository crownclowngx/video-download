using System.Net;
using System.Security.Cryptography;
using System.Text;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Network;

namespace VideoDownload.Providers.Vimeo;

public sealed class VimeoTransfer(ITransferBudget budget, HttpMessageHandler handler, Func<int>? ranges = null,
    int retries = 0) : IDisposable
{
    public static VimeoTransfer Create(ITransferBudget budget, Func<int>? ranges = null) =>
        new(budget, Handler(new("https://vod-adaptive-ak.vimeocdn.com/")), ranges, retries: 2);

    internal static HttpMessageHandler Handler(Uri origin) => LocalProxy.For(origin) is { } proxy
        ? new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false,
            Proxy = new WebProxy(proxy), ConnectTimeout = TimeSpan.FromSeconds(12), MaxResponseDrainSize = 0 }
        : new PublicMediaHandler();
    // 单独的传输实例限定到调用站点，重定向、下级清单和分片共用同一限制。
    private readonly Func<Uri, bool> accepts = Allowed;
    internal VimeoTransfer(ITransferBudget budget, HttpMessageHandler handler, Func<Uri, bool> accepts)
        : this(budget, handler) => this.accepts = accepts;
    private readonly HttpClient http = new(handler);
    public void Dispose() => http.Dispose();

    internal static bool Allowed(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == "https" && uri.UserInfo == ""
        && uri.IsDefaultPort && uri.Fragment == "" && uri.IdnHost.EndsWith(".vimeocdn.com", StringComparison.Ordinal);
    internal sealed class Expired() : Exception("点播链接过期或访问受限，请重试。");
    private static RestartRequired Changed() => new("点播分片版本或时间线已变化，请确认重下。");

    private async Task<(Uri Final, string? Tag)> Read(Part part, Stream output, long limit,
        string? prior, CancellationToken ct, TransferPurpose purpose = TransferPurpose.Download, Action<int>? received = null)
    {
        for (int hops = 0; ; hops++)
        {
            // One() 返回后已释放响应和主机配额。每次跳转都重新核对地址，重新创建无身份请求。
            var result = await One(part, output, limit, prior, ct, purpose, received);
            if (result.Redirect == null) return (part.Address, result.Tag);
            if (hops >= 3 || !Uri.TryCreate(part.Address, result.Redirect, out var next) || !accepts(next))
                throw new InvalidDataException("点播跳转越界或次数过多。");
            part = part with { Address = next };
        }
    }

    private async Task<(Uri? Redirect, string? Tag)> One(Part part, Stream output, long limit,
        string? prior, CancellationToken ct, TransferPurpose purpose, Action<int>? received)
    {
        if (!accepts(part.Address)) throw new InvalidDataException("点播链接越出允许范围。");
        using var slot = await budget.Acquire(part.Address.IdnHost, ct, purpose);
        using var request = new HttpRequestMessage(HttpMethod.Get, part.Address);
        if (part.Length != null) request.Headers.Range = new(part.Start, part.Start + part.Length - 1);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect or HttpStatusCode.MovedPermanently)
            return (response.Headers.Location ?? throw new InvalidDataException("点播跳转缺少目标。"), null);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone) throw new Expired();
        if (retries > 0 && (response.StatusCode == HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500))
            throw new HttpRequestException("Vimeo 暂时无法提供片段。", null, response.StatusCode);
        var headers = response.Content.Headers;
        if (part.Length is { } length
            ? response.StatusCode != HttpStatusCode.PartialContent || headers.ContentRange is not { Unit: "bytes" } range
                || range.From != part.Start || range.To != part.Start + length - 1
                || range.Length is not > 0 || range.Length <= range.To || headers.ContentLength != length
            : response.StatusCode != HttpStatusCode.OK)
            throw new InvalidDataException("缺少点播分片或服务器返回的范围无效。");
        if (headers.ContentLength > limit || headers.ContentEncoding.Count != 0)
            throw new InvalidDataException("点播响应超过限制或编码无效。");
        var tag = response.Headers.ETag is { IsWeak: false } etag
            ? Hash(JsonSerializer.SerializeToUtf8Bytes(new { part.Address.IdnHost, part.Address.AbsolutePath,
                etag.Tag, headers.ContentLength, Total = headers.ContentRange?.Length })) : null;
        if (prior != null)
        {
            if (prior != tag) throw Changed();
            return (null, tag);
        }
        using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
        var buffer = new byte[65536];
        long count = 0;
        while (true)
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            int n = await input.ReadAsync(buffer, deadline.Token);
            if (n == 0) break;
            await budget.Wait(n, ct);
            count += n;
            if (count > limit) throw new InvalidDataException("点播响应超过大小限制。");
            await output.WriteAsync(buffer.AsMemory(0, n), ct);
            received?.Invoke(n);
        }
        if (count == 0 || headers.ContentLength is { } size && size != count)
            throw new InvalidDataException("点播分片或清单不完整。");
        return (null, tag);
    }

    internal Task<Manifest> Read(PlaybackTrack track, double duration, CancellationToken ct) =>
        ReadManifest(track.ManifestAddress ?? track.Address, duration, track, 0, ct);

    internal Task<Manifest> ReadHls(Uri master, double duration, int limit, CancellationToken ct) =>
        ReadManifest(master, duration, null, limit, ct);

    private async Task<Manifest> ReadManifest(Uri address, double duration, PlaybackTrack? track, int limit, CancellationToken ct)
    {
        async Task<(Uri Address, string Content)> Text(Uri address)
        {
            using var sink = new MemoryStream();
            var response = await Read(new(address, 0), sink, 2 << 20, null, ct, TransferPurpose.Metadata);
            return (response.Final, new UTF8Encoding(false, true).GetString(sink.ToArray()));
        }
        try
        {
            var (uri, text) = await Text(address);
            var (width, height) = track == null ? Manifest.AvcSize(text, limit) : (track.Width!.Value, track.Height!.Value);
            var result = track?.Protocol == "http_dash_segments" ? Manifest.Dash(uri, text, width, height)
                : await Manifest.Hls(uri, text, Text, width, height);
            // Vimeo 播放器按整秒截断时长。仅在同一秒内采用清单精度，音画差仍单独检查。
            if (track == null && (double)decimal.Floor(result.Picture.Seconds) == duration)
                duration = (double)result.Picture.Seconds;
            result.Check(duration);
            if (result.Inputs.Any(r => r.Parts.Any(p => !accepts(p.Address))
                || r.Init != null && !accepts(r.Init.Address))) throw new InvalidDataException("分片地址越界。");
            return result;
        }
        catch (Exception e) when (e is System.Xml.XmlException or FormatException or ArgumentException
            or OverflowException or InvalidOperationException)
        {
            throw new InvalidDataException("点播清单格式不支持。");
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    // 禁止把清单、网页或误标的渐进文件交给本地解复用器。
    private static async Task CheckSegment(FileStream file, bool fragmented, bool init, CancellationToken ct)
    {
        file.Position = 0;
        var header = new byte[fragmented ? 12 : 377];
        if (file.Length < header.Length) throw new InvalidDataException("点播片段过短。");
        await file.ReadExactlyAsync(header, ct);
        bool valid = !fragmented ? file.Length % 188 == 0 && header[0] == 0x47 && header[188] == 0x47 && header[376] == 0x47
            : init ? header.AsSpan(4,4).SequenceEqual("ftyp"u8)
            : Encoding.ASCII.GetString(header,4,4) is "styp" or "moof" or "sidx";
        if (!valid) throw new InvalidDataException("点播片段与预期封装不符。");
        file.Position = 0;
    }

    private sealed record Saved(string Version, string? Tag, string Digest);

    internal async Task<(Manifest Plan, string[] Files, long Bytes)> Fetch(string id, Func<Task<Manifest>> resolve,
        string work, bool restart, IProgress<Transfer> progress, CancellationToken ct)
    {
        var meter = new VimeoProgress(progress);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var plan = await resolve();
                string Version(Part p) => Hash(JsonSerializer.SerializeToUtf8Bytes(new {
                    p.Address.IdnHost, p.Address.AbsolutePath, p.Start, p.Length, p.Duration
                }));
                var version = Hash(JsonSerializer.SerializeToUtf8Bytes(new {
                    id, plan.Width, plan.Height, Tracks = plan.Inputs.Select(r => new {
                        r.Sequence, Init = r.Init == null ? null : Version(r.Init), Parts = r.Parts.Select(Version)
                    })
                }));
                var paths = new List<string>();
                await using var sampling = meter.Begin(plan, version);
                foreach (var input in plan.Inputs)
                {
                    var prefix = $"stream{paths.Count}-";
                    var manifest = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:7\n")
                        .AppendLine($"#EXT-X-TARGETDURATION:{Math.Ceiling(input.Parts.Max(p => p.Duration))}")
                        .AppendLine($"#EXT-X-MEDIA-SEQUENCE:{input.Sequence}");
                    if (input.Init is { } init)
                        manifest.AppendLine($"#EXT-X-MAP:URI=\"{await Save(init, "init.mp4", ct)}\"");
                    var names = new string[input.Parts.Count];
                    // 合成清单按原始时间线写入，与各分片的完成顺序无关。失败时等同批写入全部退出再刷新。
                    var parallel = new ParallelOptions { CancellationToken = ct,
                        MaxDegreeOfParallelism = Math.Clamp(ranges?.Invoke() ?? 1, 1, 4) };
                    await Parallel.ForAsync(0, names.Length, parallel, async (i, token) =>
                    {
                        names[i] = await Save(input.Parts[i], $"{i}." + (input.Init == null ? "ts" : "m4s"), token);
                    });
                    for (int i = 0; i < input.Parts.Count; i++)
                    {
                        var part = input.Parts[i];
                        manifest.Append("#EXTINF:").Append(part.Duration.ToString(System.Globalization.CultureInfo.InvariantCulture))
                            .AppendLine(",").AppendLine(names[i]);
                    }
                    var local = Path.Combine(work, prefix + "local.m3u8");
                    await File.WriteAllTextAsync(local, manifest.AppendLine("#EXT-X-ENDLIST").ToString(), ct);
                    paths.Add(local);

                    async Task<string> Save(Part part, string suffix, CancellationToken ct)
                    {
                        var name = prefix + suffix;
                        var path = Path.Combine(work, name);
                        var meta = path + ".json";
                        long downloaded = 0;
                        if (!restart && File.Exists(meta))
                        {
                            Saved saved;
                            try { saved = JsonSerializer.Deserialize<Saved>(await File.ReadAllBytesAsync(meta, ct)) ?? throw Changed(); }
                            catch (JsonException) { throw Changed(); }
                            if (saved.Version != version || saved.Tag == null || !File.Exists(path)) throw Changed();
                            await using var file = File.OpenRead(path);
                            await CheckSegment(file, input.Init != null, part == input.Init, ct);
                            if (Convert.ToHexString(await SHA256.HashDataAsync(file, ct)) != saved.Digest) throw Changed();
                            await Read(part, Stream.Null, 64 << 20, saved.Tag, ct);
                        }
                        else
                        {
                            var pending = path + ".part";
                            string? tag;
                            string digest;
                            for (int retry = 0; ; retry++)
                            {
                                await using var file = File.Create(pending);
                                try
                                {
                                    (_, tag) = await Read(part, file, 64 << 20, null, ct, received: n =>
                                    {
                                        downloaded += n;
                                        meter.Read(n);
                                    });
                                }
                                catch (Exception e) when (retry < retries && !ct.IsCancellationRequested &&
                                    e is HttpRequestException or HttpIOException or OperationCanceledException)
                                {
                                    meter.Discard(downloaded);
                                    downloaded = 0;
                                    await Task.Delay(TimeSpan.FromSeconds(retry + 1), ct);
                                    continue;
                                }
                                await CheckSegment(file, input.Init != null, part == input.Init, ct);
                                digest = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
                                break;
                            }
                            if (!restart && File.Exists(path)) throw Changed();
                            File.Delete(meta);
                            File.Move(pending, path, true);
                            LocalData.Atomic(meta, JsonSerializer.SerializeToUtf8Bytes(new Saved(version, tag, digest)));
                        }
                        meter.Complete(name, new FileInfo(path).Length, downloaded);
                        return name;
                    }
                }
                return (plan, paths.ToArray(), meter.Saved);
            }
            catch (Expired)
            {
                if (attempt >= 1) throw new InvalidDataException("播放地址过期或权限不足，请重新核对。");
                restart = false;
                meter.Refresh();
            }
        }
    }
}
