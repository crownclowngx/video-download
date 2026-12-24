using System.Net;
using System.Security.Cryptography;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Providers.Vimeo;

namespace VideoDownload.Providers.Xiaohongshu;

// 仅接收站点核对过的播放器主地址。一次 GET，不跟随跳转，不携带页面身份。
internal sealed class XiaohongshuTransfer(ITransferBudget budget, HttpMessageHandler handler, bool ownsHandler) : IDisposable
{
    private readonly HttpClient http = new(handler, ownsHandler) { Timeout = Timeout.InfiniteTimeSpan };
    public void Dispose() => http.Dispose();
    private sealed record Saved(string Version, string? Tag, long Length, string Digest);
    private static RestartRequired Changed() => new("小红书播放版本或暂存内容已变化，请确认重新下载。");

    private static string Hash(object value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static string Version(PlaybackItem item, PlaybackTrack track) => Hash(new {
        item.Id, item.Duration, track.Protocol, track.Width, track.Height, track.Bytes,
        track.Address.IdnHost, track.Address.AbsolutePath, track.Video, track.Audio
    });

    internal Task Probe(PlaybackTrack track, CancellationToken ct) =>
        Receive(track, null, null, null, null, ct);

    internal async Task<string> Fetch(PlaybackItem item, PlaybackTrack track, string work, bool restart,
        Func<Task<(PlaybackItem Item, PlaybackTrack Track)>> refresh, IProgress<Transfer> progress, CancellationToken ct)
    {
        var path = Path.Combine(work, "primary.mp4");
        var meta = path + ".json";
        string version = Version(item, track);
        Saved? saved = null;
        if (!restart && Directory.EnumerateFiles(work, "stream*-*.json").Any()) throw Changed();
        if (!restart && File.Exists(meta))
        {
            try { saved = JsonSerializer.Deserialize<Saved>(await File.ReadAllBytesAsync(meta, ct)) ?? throw Changed(); }
            catch (JsonException) { throw Changed(); }
            if (!File.Exists(path) || saved.Version != version || saved.Length <= 0 || saved.Length > track.Bytes
                || saved.Tag == null) throw Changed();
        }
        else if (!restart && File.Exists(path) && new FileInfo(path).Length != 0) throw Changed();

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await Receive(track, path, version, saved, progress, ct);
                return path;
            }
            catch (VimeoTransfer.Expired)
            {
                if (attempt != 0) throw new InvalidDataException("主播放地址过期或访问受限，请重新分享笔记。");
                progress.Report(new("正在刷新小红书播放地址"));
                var updated = await refresh();
                if (Version(updated.Item, updated.Track) != version) throw Changed();
                track = updated.Track;
            }
        }
    }

    private async Task Receive(PlaybackTrack track, string? path, string? version, Saved? saved,
        IProgress<Transfer>? progress, CancellationToken ct)
    {
        var size = track.Bytes!.Value;
        var offset = saved?.Length ?? 0;
        var probe = path == null || offset == size;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        await using var file = saved == null ? null : new FileStream(path!, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (file != null)
        {
            if (file.Length < offset || offset == size && file.Length != size) throw Changed();
            while (file.Position < offset)
            {
                int n = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(offset - file.Position, buffer.Length)), ct);
                if (n == 0) throw Changed();
                digest.AppendData(buffer, 0, n);
            }
            if (Convert.ToHexString(digest.GetCurrentHash()) != saved!.Digest) throw Changed();
        }
        using var slot = await budget.Acquire(track.Address.IdnHost, ct,
            probe ? TransferPurpose.Metadata : TransferPurpose.Download);
        using var request = new HttpRequestMessage(HttpMethod.Get, track.Address);
        request.Headers.Range = probe ? new(0, 11) : new(offset, size - 1);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone) throw new VimeoTransfer.Expired();
        if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new SitePauseRequired("小红书限制了下载频率，请稍后继续。");
        var headers = response.Content.Headers;
        var partial = response.StatusCode == HttpStatusCode.PartialContent;
        if (saved != null && !partial) throw Changed();
        if (headers.ContentEncoding.Count != 0 || (partial
            ? headers.ContentRange is not { Unit: "bytes" } r || r.Length != size || r.From != (probe ? 0 : offset)
                || r.To != (probe ? 11 : size - 1) || headers.ContentLength != (probe ? 12 : size - offset)
            : response.StatusCode != HttpStatusCode.OK || headers.ContentRange != null || headers.ContentLength != size))
            throw new InvalidDataException("主播放 MP4 的响应区间或长度不符合笔记信息。");
        var tag = response.Headers.ETag is { IsWeak: false } etag ? Hash(etag.Tag) : null;
        if (saved != null && tag != saved.Tag) throw Changed();
        await using var input = await response.Content.ReadAsStreamAsync(idle.Token);
        if (probe || offset == 0)
        {
            await input.ReadExactlyAsync(buffer.AsMemory(0, 12), idle.Token);
            await budget.Wait(12, ct);
            if (!buffer.AsSpan(4, 4).SequenceEqual("ftyp"u8)) throw new InvalidDataException("主播放地址未返回 MP4 文件。");
            if (probe) return;
        }
        await using var fresh = file == null ? File.Create(path!) : null;
        var target = file ?? fresh!;
        if (file == null) File.Delete(path + ".json");
        target.SetLength(offset);
        long checkpoint = offset;
        if (offset == 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, 12), ct);
            digest.AppendData(buffer, 0, 12);
        }
        while (target.Position < size)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(30));
            int n = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, size - target.Position)), idle.Token);
            if (n == 0) throw new InvalidDataException("主播放视频传输提前结束，请重试。");
            await budget.Wait(n, ct);
            await target.WriteAsync(buffer.AsMemory(0, n), ct);
            digest.AppendData(buffer, 0, n);
            if (checkpoint == 0 || target.Position == size || target.Position - checkpoint >= 1024 * 1024)
            {
                await target.FlushAsync(ct);
                checkpoint = target.Position;
                LocalData.Atomic(path + ".json", JsonSerializer.SerializeToUtf8Bytes(
                    new Saved(version!, tag, checkpoint, Convert.ToHexString(digest.GetCurrentHash()))));
            }
            progress!.Report(new("下载小红书视频", target.Position, size, tag == null ? Recovery.Restart : Recovery.Bytes));
        }
    }
}
