using System.Globalization;
using System.Net;
using System.Text;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;

namespace VideoDownload.Providers.Bilibili;

public sealed partial class BiliSite
{
    private record HlsSelection(HlsVariant? Variant, HlsAudio? Audio, HlsMedia First, HlsMedia? Second,
        HlsVariant[] Variants, HlsAudio[] Audios)
    {
        public long Seconds => (long)Math.Round(First.Seconds);
    }

    private async Task<HlsPlaylist> ReadHls(Uri uri, CancellationToken ct)
    {
        var (bytes, finalUri) = await transfer.ReadAssetResponse(uri, ct, redirects: true, purpose: TransferPurpose.Metadata);
        return HlsPlaylist.Parse(finalUri, Decode(bytes));
    }

    private async Task<HlsSelection> SelectHls(Uri uri, MediaOptions options, CancellationToken ct)
    {
        var list = await ReadHls(uri, ct);
        if (list.Media is { } single)
        {
            if (options.QualityLimit > 0 || options.Codec.Length > 0 || options.FrameRate > 0
                || options.Range.Length > 0 || options.AudioBitrate > 0 || options.AudioTrack.Length > 0
                || options.Audio is not ("" or "AAC"))
                throw new InvalidOperationException("此 HLS 只提供单一媒体流，请用自动规格。");
            return new(null, null, single, null, [], []);
        }
        if (options.AudioBitrate > 0)
            throw new InvalidOperationException("该 HLS 列表未提供独立音轨码率，请用自动音质。");
        var variant = list.Variants.Where(v =>
                (options.QualityLimit <= 0 || v.Height > 0 && Math.Min(v.Height, v.Width) <= options.QualityLimit)
                && (options.Codec == "" || VideoCodec(v) == options.Codec)
                && (options.Range == "" || v.Range == options.Range)
                && (options.FrameRate == 0 || v.Frames == options.FrameRate)
                && (options.Mode == MediaMode.Video || options.Audio == "" || options.Audio == AudioCodec(v))
                && (options.Mode != MediaMode.VideoAndAudio || options.Container != "MP4" || AudioCodec(v) != "FLAC")
                && (options.Mode == MediaMode.Video || options.AudioTrack == ""
                    || list.Audio.Any(a => a.Group == v.AudioGroup && a.Id == options.AudioTrack)))
            .OrderByDescending(v => Math.Min(v.Width, v.Height)).ThenBy(v => v.Range != "SDR")
            .ThenByDescending(v => v.Rate).FirstOrDefault()
            ?? throw new InvalidOperationException("HLS 点播没有符合所选画质或音轨的变体。");
        var audios = list.Audio.Where(a => a.Group == variant.AudioGroup).ToArray();
        if (variant.AudioGroup.Length > 0 && audios.Length == 0)
            throw new InvalidOperationException("HLS 变体引用了缺失的音轨组。");
        var audio = options.Mode == MediaMode.Video ? null : audios
            .Where(a => options.AudioTrack == "" || a.Id == options.AudioTrack)
            .OrderByDescending(a => a.Default).FirstOrDefault();
        var firstUri = options.Mode == MediaMode.Audio && audio?.Uri != null ? audio.Uri : variant.Uri;
        var first = (await ReadHls(firstUri, ct)).Media
            ?? throw new InvalidOperationException("HLS 变体没有返回媒体列表。");
        var second = options.Mode == MediaMode.VideoAndAudio && audio?.Uri != null
            ? (await ReadHls(audio.Uri, ct)).Media
                ?? throw new InvalidOperationException("HLS 音轨没有返回媒体列表。")
            : null;
        if (second != null && Math.Abs(first.Seconds - second.Seconds) > Math.Max(2, first.Seconds * .02m))
            throw new InvalidOperationException("HLS 音视频列表时长不一致。");
        return new(variant, audio, first, second, list.Variants.ToArray(), list.Audio.ToArray());
    }

    private static string VideoCodec(HlsVariant v)
    {
        foreach (var codec in v.Codecs.ToLowerInvariant().Split(','))
        {
            var name = codec.Trim().Split('.')[0];
            if (name is "avc1" or "avc3")
                return "AVC";
            if (name is "hev1" or "hvc1" or "dvh1" or "dvhe")
                return "HEVC";
            if (name == "av01")
                return "AV1";
        }
        return "";
    }

    private static string AudioCodec(HlsVariant? variant)
    {
        foreach (var codec in (variant?.Codecs ?? "").ToLowerInvariant().Split(','))
        {
            var name = codec.Trim().Split('.')[0];
            if (name is "ec-3" or "eac3")
                return "E-AC-3";
            if (name == "mp4a")
                return "AAC";
            if (name == "flac")
                return "FLAC";
        }
        return "";
    }

    private static void ValidateHlsDuration(HlsSelection picked, Part p)
    {
        if (p.Seconds > 0 && Math.Abs(picked.Seconds - p.Seconds) > Math.Max(3, p.Seconds * .05))
            throw new InvalidOperationException("HLS 播放列表时长与来源不符，请重新核对该媒体。");
    }

    private async Task<Availability> InspectHls(Uri uri, Part p, MediaOptions options, CancellationToken ct)
    {
        var picked = await SelectHls(uri, options, ct);
        ValidateHlsDuration(picked, p);
        var bytes = picked.Variant?.Rate is > 0 and var rate && picked.Seconds > 0
            && rate < long.MaxValue / picked.Seconds ? (long?)(rate * picked.Seconds / 8) : null;
        return new(Access.Allowed, p.Source == BiliSource.CoursePreview ? "仅保存当前授权的试看内容。" : "", bytes,
            options.Mode == MediaMode.Audio ? Playback.AudioExtension(AudioCodec(picked.Variant)) : options.Container.ToLowerInvariant(),
            Estimated: bytes.HasValue, TemporaryBytes: bytes ?? 0,
            Media: new(
                Qualities(picked.Variants.Select(v => Math.Min(v.Width, v.Height))),
                picked.Variants.Select(VideoCodec).Where(c => c.Length > 0).Distinct().ToArray(),
                picked.Variants.Select(AudioCodec).Where(c => c.Length > 0).Distinct().ToArray(),
                picked.Variants.Select(v => v.Range).Distinct().ToArray(),
                picked.Variants.Select(v => v.Frames).Where(f => f > 0).Distinct().ToArray(),
                AudioTracks: picked.Audios.Select(a => new MediaTrackChoice(a.Id, a.Name)).DistinctBy(a => a.Id).ToArray()));
    }

    private async Task DownloadHls(Uri uri, Part p, Output output, string work, MediaSession session,
        bool restart, IReadOnlyList<MediaChapter> chapters, IProgress<Transfer> progress, CancellationToken ct)
    {
        var options = output.Options.Media!;
        var picked = await SelectHls(uri, options, ct);
        ValidateHlsDuration(picked, p);
        if (options.Mode == MediaMode.Audio && Path.GetExtension(output.Path) != "." + Playback.AudioExtension(AudioCodec(picked.Variant)))
            throw new InvalidOperationException("HLS 音轨的输出后缀已变化，请重新确认保存清单。");
        var totalSegments = picked.First.Segments.Count + (picked.Second?.Segments.Count ?? 0);
        var finished = 0;
        var meter = new BiliTransfer.RateMeter();
        long done = 0;
        var inputs = new List<string> { await LocalList("hls0", picked.First) };
        if (picked.Second != null)
            inputs.Add(await LocalList("hls1", picked.Second));
        progress.Report(new("正在合并媒体", done, done, Recovery.Step));
        var audioCodec = ProbeCodec(AudioCodec(picked.Variant));
        if (audioCodec == "" && (options.Mode == MediaMode.Audio || options.Audio == "AAC"))
            audioCodec = "aac";
        var expected = new MediaExpectation(ContainerFor(output),
            options.Mode == MediaMode.Audio || picked.Variant == null ? "" : ProbeCodec(VideoCodec(picked.Variant)),
            options.Mode == MediaMode.Video ? "" : audioCodec,
            picked.Variant?.Width ?? 0, picked.Variant?.Height ?? 0, options.FrameRate, chapters.Count,
            MaxShortEdge: options.QualityLimit);
        await session.Mux(inputs.ToArray(), false, output.Path, options, picked.Seconds, ct, expected,
            new(Audio: new(picked.Second == null ? 0 : 1)), chapters,
            () => progress.Report(new("正在校验成品", done, done, Recovery.Step)));

        async Task<string> LocalList(string label, HlsMedia list)
        {
            var folder = Path.Combine(work, label);
            Directory.CreateDirectory(folder);
            var target = Path.Combine(folder, "input.m3u8");
            var targetDuration = (int)Math.Ceiling(list.Segments.Max(seg => seg.Seconds));
            var manifest = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:7\n")
                .Append("#EXT-X-TARGETDURATION:").Append(targetDuration).Append('\n')
                .Append("#EXT-X-MEDIA-SEQUENCE:").Append(list.Sequence).Append('\n')
                .Append("#EXT-X-PLAYLIST-TYPE:VOD\n");
            // 枚举器按播放顺序构造清单，下载完成顺序只影响进度。
            IEnumerable<(HlsInput Input, string Name, string Index, string Map, decimal Seconds)> Parts()
            {
                HlsInput? previousMap = null;
                var name = "";
                for (var i = 0; i < list.Segments.Count; i++)
                {
                    var segment = list.Segments[i];
                    if (segment.Discontinuity)
                        manifest.AppendLine("#EXT-X-DISCONTINUITY");
                    if (segment.Map != previousMap)
                    {
                        if (segment.Map == null)
                            throw new InvalidOperationException("HLS 清单切换到无初始化段的分片，无法安全封装。");
                        name = $"init{i}.mp4";
                        yield return (segment.Map, name, $"map-{i}", "", 0);
                        manifest.Append("#EXT-X-MAP:URI=\"").Append(name).AppendLine("\"");
                        previousMap = segment.Map;
                    }
                    name = $"segment{i}." + (segment.Map == null ? "ts" : "m4s");
                    yield return (segment.Input, name, $"{list.Sequence + i}", segment.Map?.Uri.AbsolutePath ?? "",
                        segment.Seconds);
                    manifest.Append("#EXTINF:").Append(segment.Seconds.ToString(CultureInfo.InvariantCulture))
                        .AppendLine(",").AppendLine(name);
                }
            }

            var sync = new object();
            var settings = new ParallelOptions
            {
                MaxDegreeOfParallelism = transfer.Parallelism(api.Policy.HlsParallelism),
                CancellationToken = ct
            };
            await Parallel.ForEachAsync(Parts(), settings, async (part, token) =>
            {
                long received = 0, highWater = -1;
                var input = part.Input;
                var variant = picked.Variant;
                var identity = $"{p.Key}|{label}|{picked.Audio?.Id}|{variant?.Rate}|{variant?.Codecs}|"
                    + $"{variant?.Width}x{variant?.Height}|{variant?.Frames}|{variant?.Range}|"
                    + $"{part.Index}|{part.Seconds.ToString(CultureInfo.InvariantCulture)}|{part.Map}|{input.Uri.AbsolutePath}|{input.Range}";
                var path = Path.Combine(folder, part.Name);
                void Report(long bytes, long? total, Recovery recovery, double speed)
                {
                    lock (sync)
                    {
                        // 首次报告是已复用长度，后续只统计超过本片历史位置的新增字节。
                        if (highWater >= 0 && bytes > highWater)
                            meter.Add(bytes - highWater);
                        highWater = Math.Max(highWater, bytes);
                        done += bytes - received;
                        received = bytes;
                        progress.Report(new($"下载 HLS 分片 {Math.Min(totalSegments, finished + 1)}/{totalSegments}",
                            done, null, Recovery.Segment, meter.Speed));
                        if (meter.ShouldReport)
                            meter.Reported();
                    }
                }
                // 已结束的播放列表以分片为最小恢复单位，版本变更仅重取该片。
                await transfer.Fetch([input.Uri], path, identity, input.Range?.Length ?? 0, true, Report, token,
                    input.Range, recheck: true,
                    waiting: stage =>
                    {
                        lock (sync)
                            progress.Report(new(stage, done, null, Recovery.Segment));
                    });
                lock (sync)
                {
                    if (part.Seconds > 0)
                        finished++;
                }
            });
            manifest.AppendLine("#EXT-X-ENDLIST");
            await File.WriteAllTextAsync(target, manifest.ToString(), ct);
            return target;

        }
    }

    private static bool Refreshable(HttpRequestException error) =>
        error.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone or HttpStatusCode.NotFound;
}
