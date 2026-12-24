using System.Security.Cryptography;
using System.Web;
using VideoDownload.Infrastructure.Extraction;

namespace VideoDownload.Providers.YouTube;

// 只把稳定的表示和媒体版本做摘要，签名、过期时间、CDN 主机均不落盘。
internal sealed class Track(PlaybackTrack source, string fingerprint)
{
    public PlaybackTrack Source => source;
    public long Size => source.Bytes!.Value;
    public string Fingerprint => fingerprint;
    public int Quality => Math.Min(source.Width ?? 0, source.Height ?? 0);

    private static bool Allowed(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == "https" && uri.UserInfo == "" && uri.IsDefaultPort
        && uri.IdnHost.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath == "/videoplayback" && uri.Fragment == "";

    // 跳转可以更换 CDN 和签名，但不能更换资源、表示或版本，也不能覆盖请求的 Range。
    public bool SameTrack(Uri target)
    {
        if (!Allowed(target)) return false;
        var original = HttpUtility.ParseQueryString(source.Address.Query);
        var next = HttpUtility.ParseQueryString(target.Query);
        return next["range"] == null && next["id"] == original["id"]
            && next["itag"] == original["itag"] && next["clen"] == original["clen"]
            && next["lmt"] == original["lmt"];
    }

    public static Track? Parse(string id, PlaybackTrack track)
    {
        var uri = track.Address;
        if (track.Protected || track.Protocol != "https" || track.Bytes is not (> 0 and <= long.MaxValue / 2)
            || !Allowed(uri)
            || track.UserAgent?.Any(c => c < 32 || c > 126) == true)
            return null;
        var query = HttpUtility.ParseQueryString(uri.Query);
        var version = query["lmt"];
        var format = query["itag"];
        if (version is not { Length: > 0 and <= 24 } || !version.All(char.IsAsciiDigit)
            || format is not { Length: > 0 and <= 10 } || !format.All(char.IsAsciiDigit)
            || query["clen"] != track.Bytes.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
            || query["range"] != null)
            return null;
        var key = JsonSerializer.SerializeToUtf8Bytes(new { id, format, version, track.Bytes,
            track.Video, track.Audio, track.Width, track.Height, track.Fps, track.Language });
        return new(track, Convert.ToHexString(SHA256.HashData(key)));
    }
}

internal sealed record Pair(Track Video, Track Audio, long Seconds)
{
    public long Bytes => Video.Size + Audio.Size;
    public string Version => Video.Fingerprint + Audio.Fingerprint;
}

internal sealed class Tracks(string title, long seconds, Track[] videos, Track[] audios)
{
    public string Title => title;
    public MediaAvailability Choices => new(
        Qualities: videos.Select(v => v.Quality).Distinct().Select(q => new MediaQualityChoice(q, $"{q}p")).ToArray(),
        Codecs: ["h264"], Audio: ["aac"]);

    public static Tracks From(string id, PlaybackItem item)
    {
        if (item.Id != id)
            throw new InvalidDataException("返回的视频与请求不一致。");
        if (item.State is not ("not_live" or "was_live") || item.Duration is not (> 0 and < long.MaxValue))
            throw new InvalidDataException("仅支持时长确定的点播视频，不支持直播或状态未知的媒体。");
        var tracks = item.Tracks.Select(t => Track.Parse(id, t)).OfType<Track>().ToArray();
        var videos = tracks.Where(t => t.Source.Audio == "none" && t.Quality > 0
                && t.Source.Video.StartsWith("avc1.", StringComparison.Ordinal))
            .OrderByDescending(t => t.Quality).ThenByDescending(t => t.Size).ThenBy(t => t.Fingerprint).ToArray();
        var audios = tracks.Where(t => t.Source.Video == "none" && t.Source.Audio == "mp4a.40.2")
            .OrderByDescending(t => t.Size).ThenBy(t => t.Fingerprint).ToArray();
        if (videos.Length == 0 || audios.Length == 0)
            throw new InvalidDataException("没有版本和长度可验证的独立 H.264 与 AAC 播放轨，请换用其他点播内容。");
        return new(item.Title, Math.Max(1, (long)Math.Round(item.Duration.Value)), videos, audios);
    }

    public Pair? Select(Options options, string? preferredVersion = null)
    {
        if (options.Format != "" || options.Media is not { Mode: MediaMode.VideoAndAudio, Container: "mp4",
            Codec: "" or "h264", Audio: "" or "aac", AudioTrack: "", Range: "", FrameRate: 0,
            AudioBitrate: 0, EmbedChapters: false, QualityLimit: >= 0 } spec)
            return null;
        var eligible = videos.Where(v => spec.QualityLimit == 0 || v.Quality <= spec.QualityLimit);
        // 新增更高画质或更大音轨不应挤掉仍可用的原组合。最终仍须复核两条断点。
        if (preferredVersion != null)
        {
            var picture = eligible.FirstOrDefault(v => preferredVersion.StartsWith(v.Fingerprint, StringComparison.Ordinal));
            var sound = audios.FirstOrDefault(a => preferredVersion.EndsWith(a.Fingerprint, StringComparison.Ordinal));
            if (picture != null && sound != null && picture.Fingerprint + sound.Fingerprint == preferredVersion)
                return new(picture, sound, seconds);
        }
        var video = eligible.FirstOrDefault();
        return video == null ? null : new(video, audios[0], seconds);
    }
}
