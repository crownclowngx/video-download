using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;

namespace VideoDownload.Providers.NetEase;

public sealed class CourseTransfer(CourseHttp http, MediaTools tools)
{
    private static readonly MediaExpectation Expected = new(new("mp4", "mp4"));
    private record Receipt(string Id, string? Tag, long? Total, long Length, string Hash, bool Complete);

    private static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal async Task Save(Output output, string work, Uri referer, StreamChoice choice, long seconds,
        bool restart, IProgress<Transfer> progress, CancellationToken ct)
    {
        var media = await tools.Ensure(progress, ct);
        var options = output.Options.Media ?? new();
        var identity = $"{output.File.Site}/{output.File.Key}/{choice.Level}/{choice.Hls}";
        var parts = new List<Uri> { choice.Uri };
        PointPlaylist? playlist = null;
        if (choice.Hls)
        {
            var raw = await http.Read(choice.Uri, referer, null, null, null, null, async response =>
            {
                response.EnsureSuccessStatusCode();
                await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, ct);
                var bytes = await response.Content.ReadAsByteArrayAsync(ct);
                await http.Budget.Wait(bytes.Length, ct);
                return PointPlaylist.Parse(response.RequestMessage?.RequestUri ?? choice.Uri, Encoding.UTF8.GetString(bytes));
            }, ct, TransferPurpose.Metadata);
            playlist = raw;
            parts = raw.Segments;
            if (seconds > 0 && Math.Abs(raw.Seconds - seconds) > Math.Max(3, seconds * .02))
                throw new InvalidDataException("清单时长与课时不一致，可能只返回了试看内容。");
            if (seconds <= 0)
                seconds = raw.Seconds;
            identity += raw.Local + string.Join('\n', parts.Select(u => u.GetLeftPart(UriPartial.Path)));
        }
        else
            identity += choice.Uri.GetLeftPart(UriPartial.Path);
        var manifest = Path.Combine(work, "course.version");
        var fingerprint = Digest(identity);
        if (!restart && File.Exists(manifest) && File.ReadAllText(manifest) != fingerprint)
            throw new RestartRequired("视频版本、画质或分片已变化，需要重新下载。");
        var dir = Path.Combine(work, "course");
        Directory.CreateDirectory(dir);
        if (restart)
            foreach (var file in Directory.EnumerateFiles(dir))
                if (Path.GetExtension(file) is ".ts" or ".json" or ".mp4" or ".m3u8")
                    File.Delete(file);
        LocalData.Atomic(manifest, Encoding.ASCII.GetBytes(fingerprint));
        var direct = Path.Combine(dir, "input.mp4");
        long done = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            var path = playlist == null ? direct : Path.Combine(dir, $"{i + 1:D6}.ts");
            var stage = playlist == null ? "正在下载视频" : $"正在下载分片 {i + 1}/{parts.Count}";
            done += await Fetch(parts[i], referer, path, $"{fingerprint}/{i}", choice.Hls, done, stage, progress, ct);
        }
        ct.ThrowIfCancellationRequested();
        if (playlist == null)
        {
            progress.Report(new("正在校验成品", done, done, Recovery.Step));
            await media.Validate(direct, output.Path, options, seconds, Expected, ct);
            File.Move(direct, output.Path, true);
        }
        else
        {
            var input = Path.Combine(dir, "input.m3u8");
            await File.WriteAllTextAsync(input, playlist.Local, ct);
            progress.Report(new("正在封装视频", done, done, Recovery.Step));
            await media.Mux([input], false, output.Path, options, seconds, ct, Expected,
                new MediaMapping(new(0, 0), new(0, 0)), verifying: () =>
                    progress.Report(new("正在校验成品", done, done, Recovery.Step)));
        }
    }

    private async Task<long> Fetch(Uri uri, Uri referer, string path, string id, bool segment, long prior,
        string stage, IProgress<Transfer> progress, CancellationToken ct)
    {
        var receipt = path + ".json";
        Receipt? old = null;
        if (File.Exists(path) && new FileInfo(path).Length > 0)
        {
            if (File.Exists(receipt))
            {
                try { old = JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(receipt)); }
                catch (JsonException) { }
            }
            if (old?.Id != id || old.Tag == null || old.Total == null || old.Length != new FileInfo(path).Length)
                throw new RestartRequired("现有片段缺少可靠的版本信息，需要重新下载。");
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        if (old != null)
        {
            await using var input = File.OpenRead(path);
            int read;
            while ((read = await input.ReadAsync(buffer, ct)) > 0)
                hash.AppendData(buffer, 0, read);
            if (Convert.ToHexString(hash.GetCurrentHash()) != old.Hash)
                throw new RestartRequired("暂存内容发生变化，请确认重新下载。");
        }
        var range = old?.Complete == true ? new RangeHeaderValue(0, 0) : new RangeHeaderValue(old?.Length ?? 0, null);
        return await http.Read(uri, referer, null, null, range, old?.Tag, async response =>
        {
            if (old != null && response.StatusCode is HttpStatusCode.OK or HttpStatusCode.RequestedRangeNotSatisfiable)
                throw new RestartRequired("服务器无法确认已下载的内容，需要重新下载。");
            response.EnsureSuccessStatusCode();
            var headers = response.Content.Headers;
            var tag = response.Headers.ETag is { IsWeak: false } strong ? strong.Tag : null;
            var partial = response.StatusCode == HttpStatusCode.PartialContent;
            var extent = headers.ContentRange;
            long? total = partial ? extent?.Length : headers.ContentLength;
            if (old != null && (old.Tag != tag || old.Total != total))
                throw new RestartRequired("视频版本已变化，需要重新下载。");
            var requested = range.Ranges.Single();
            if (partial && (extent?.Unit != "bytes" || extent.From != requested.From || total is not > 0
                || extent.To != (requested.To ?? total - 1)
                || headers.ContentLength != null && headers.ContentLength != extent.To - extent.From + 1))
                throw new InvalidDataException("媒体响应区间不正确。");
            if (old?.Complete == true)
            {
                progress.Report(new(stage, prior + old.Length, segment ? null : total, Recovery.Segment));
                return old.Length;
            }
            var received = old?.Length ?? 0;
            var resumable = tag != null && total > 0;
            var recovery = segment ? Recovery.Segment : resumable ? Recovery.Bytes : Recovery.Restart;
            var complete = false;
            var started = Stopwatch.GetTimestamp();
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                await using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 65536, true);
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (true)
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(45));
                    var n = await stream.ReadAsync(buffer, idle.Token);
                    idle.CancelAfter(Timeout.Infinite);
                    if (n == 0)
                        break;
                    await http.Budget.Wait(n, ct);
                    if (received == 0 && segment && buffer[0] != 0x47)
                        throw new InvalidDataException("没有收到有效的 TS 分片。");
                    if (received + n > total)
                        throw new InvalidDataException("返回的数据超过媒体长度。");
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                    hash.AppendData(buffer, 0, n);
                    received += n;
                    var speed = (received - (old?.Length ?? 0)) / Math.Max(.1, Stopwatch.GetElapsedTime(started).TotalSeconds);
                    progress.Report(new(stage, prior + received, segment ? null : total, recovery, speed));
                }
                if (received <= 0 || total != null && received != total)
                    throw new InvalidDataException("媒体下载不完整。");
                complete = true;
                return received;
            }
            finally
            {
                if (!complete && segment && !resumable)
                    File.Delete(path);
                else if (received > 0)
                    LocalData.Atomic(receipt, JsonSerializer.SerializeToUtf8Bytes(new Receipt(id, tag, total,
                        received, Convert.ToHexString(hash.GetHashAndReset()), complete || received == total)));
            }
        }, ct);
    }
}
