using System.Net;
using VideoDownload.Infrastructure.Media;

namespace VideoDownload.Providers.Bilibili;

public sealed partial class BiliSite
{
    private record PlaybackSource(Playback? Media = null, Uri? Hls = null, Uri? Direct = null);

    private static OutputProfile Profile(Part p) => p.Source switch
    {
        BiliSource.Music => BiliCatalog.MusicProfile,
        BiliSource.Replay or BiliSource.ReplaySlice => BiliCatalog.ReplayProfile,
        _ => BiliCatalog.VideoProfile,
    };

    private async Task<PlaybackSource> ReplayPlayback(Part part, CancellationToken ct)
    {
        var data = await catalog.ReplayInfo(part, ct);
        Playback.CheckRestrictions(data);
        var video = data["video_info"] as JsonObject ?? data;
        Playback.CheckRestrictions(video);
        if (video["dash"] != null || video.Rows("durl").Any())
            return new(Media: Playback.Parse(data, part));
        var url = new[] { video.S("hls_url"), video.S("stream"), video.S("play_url"),
            video.S("playUrl"), video.S("video_url"), video.S("videoUrl"), video.S("record_url") }
            .FirstOrDefault(value => value.Length > 0);
        if (url == null)
            throw new InvalidOperationException("该场次暂无可点播的回放，可能仍在生成、已过期或当前账号无权播放。");
        var address = BiliApi.Asset(url);
        return address.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
            || address.AbsolutePath.Contains("/hls-record-gateway/", StringComparison.Ordinal)
            || url == video.S("hls_url") ? new(Hls: address) : new(Direct: address);
    }

    private async Task<List<Track>> MusicTracks(Part part, CancellationToken ct)
    {
        var data = await catalog.MusicApi("url", $"sid={part.Aid}&privilege=2&quality=0",
            BiliCatalog.MusicPage(part.Aid), ct);
        if (Playback.IsPreview(data))
            throw new InvalidOperationException("该音频仅提供试听，当前账号无法取得完整音轨。");
        Playback.CheckRestrictions(data);
        List<Track> candidates = [];
        foreach (var item in data.Rows("qualities").Prepend(data))
        {
            if (Playback.IsPreview(item) || item["cdns"] is not JsonArray cdns || item.S("type") == "-1")
                continue;
            Playback.CheckRestrictions(item);
            var sources = cdns.OfType<JsonValue>().Select(v => v.ToString()).Where(v => v.Length > 0)
                .Distinct().Select(BiliApi.TryAsset).OfType<Uri>().ToArray();
            var path = sources.FirstOrDefault()?.AbsolutePath;
            if (path == null)
                continue;
            var codec = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".m4a" or ".aac" => "AAC",
                ".mp3" => "MP3",
                ".flac" => "FLAC",
                _ => item.S("codec").ToLowerInvariant() switch
                {
                    "aac" => "AAC",
                    "mp3" => "MP3",
                    "flac" => "FLAC",
                    _ => "",
                },
            };
            if (codec.Length == 0)
                continue;
            var bitrate = item.N("bandwidth");
            if (bitrate <= 0)
                bitrate = item.S("type") switch { "0" => 128000, "1" => 192000, "2" => 320000, _ => 0 };
            if (codec == "FLAC" && item.N("bandwidth") <= 0)
                bitrate = 0;
            var size = item.N("size");
            // 站点对部分残留曲目返回几十字节的占位响应。这些地址无法交付目录标明的完整音轨。
            if (size is > 0 and < 1024 && part.Seconds >= 30)
                continue;
            candidates.Add(new($"au{part.Aid}-{codec}-{item.S("type")}-{bitrate}", codec, "", 0,
                size, sources, Bitrate: bitrate, Label: codec));
        }
        if (candidates.Count == 0)
            throw new InvalidOperationException("站点未返回当前账号可访问且格式可识别的音轨。");
        return candidates.DistinctBy(t => t.Id).ToList();
    }

    private static Track SelectMusic(List<Track> tracks, MediaOptions options) => tracks
        .Where(t => (options.Audio.Length == 0 || t.Codec == options.Audio)
            && (options.AudioBitrate <= 0 || t.Bitrate == options.AudioBitrate)
            && (options.AudioTrack.Length == 0 || t.Id == options.AudioTrack))
        .OrderByDescending(t => t.Codec == "FLAC").ThenByDescending(t => t.Bitrate).FirstOrDefault()
        ?? throw new InvalidOperationException("所选音质或音轨当前不可用。");

    private async Task<Availability> InspectMusic(Part part, MediaOptions options, CancellationToken ct)
    {
        var tracks = await MusicTracks(part, ct);
        var chosen = SelectMusic(tracks, options);
        return new(Bytes: chosen.Size > 0 ? chosen.Size : null,
            Extension: Playback.AudioExtension(chosen.Codec),
            TemporaryBytes: Math.Max(0, chosen.Size),
            Media: new(
                Audio: tracks.Select(t => t.Codec).Distinct().ToArray(),
                AudioBitrates: tracks.Select(t => t.Bitrate).Where(n => n > 0).Distinct().ToArray(),
                AudioTracks: tracks.Select(t => new MediaTrackChoice(t.Id, t.Bitrate > 0
                    ? $"{t.Codec} · {t.Bitrate / 1000} kb/s" : t.Codec)).ToArray()));
    }

    private async Task DownloadMusic(Part part, Output output, string work, MediaSession session, bool restart,
        IProgress<Transfer> progress, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var track = SelectMusic(await MusicTracks(part, ct), output.Options.Media!);
            if (Path.GetExtension(output.Path) != "." + Playback.AudioExtension(track.Codec))
                throw new InvalidOperationException("可用音轨的输出后缀已变化，请重新确认保存清单。");
            try
            {
                await DownloadDirect(track.Urls, part, output, work, session, restart, progress, ct,
                    new(ContainerFor(output), AudioCodec: ProbeCodec(track.Codec)), track.Id, track.Size);
                return;
            }
            catch (HttpRequestException e) when (attempt < api.Policy.AddressRefreshes && Refreshable(e))
            {
                progress.Report(new("正在刷新下载地址"));
            }
        }
    }

    private async Task DownloadDirect(Uri[] urls, Part part, Output output, string work, MediaSession session,
        bool restart, IProgress<Transfer> progress, CancellationToken ct, MediaExpectation expected,
        string reference = "", long size = 0)
    {
        var path = Path.Combine(work, "direct.part");
        long done = 0;
        await transfer.Fetch(urls, path, part.Key + "|direct|" + reference, size, restart,
            (count, total, mode, speed) =>
            {
                done = count;
                progress.Report(new("正在下载媒体", count, total, mode, speed));
            }, ct, waiting: stage => progress.Report(new(stage, done, null, Recovery.Checking)));
        void Verify() => progress.Report(new("正在校验成品", done, done, Recovery.Step));
        if (output.Options.Media!.Mode is MediaMode.Audio or MediaMode.VideoAndAudio)
        {
            try
            {
                Verify();
                await session.Validate(path, output.Path, output.Options.Media!, part.Seconds, expected, ct);
                File.Copy(path, output.Path, true);
                return;
            }
            catch (InvalidDataException) { }
        }
        progress.Report(new("正在封装媒体", done, done, Recovery.Step));
        await session.Mux([path], false, output.Path, output.Options.Media!, part.Seconds, ct, expected, new(), verifying: Verify);
    }
}
