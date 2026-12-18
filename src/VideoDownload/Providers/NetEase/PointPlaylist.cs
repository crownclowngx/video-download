using System.Globalization;
using System.Text;

namespace VideoDownload.Providers.NetEase;

/// <summary>网易合轨 TS 点播子集。只把本地生成的文件名交给 FFmpeg。</summary>
internal sealed record PointPlaylist(List<Uri> Segments, string Local, long Seconds)
{
    public static PointPlaylist Parse(Uri source, string raw)
    {
        var lines = raw.TrimStart('\uFEFF').Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.FirstOrDefault() != "#EXTM3U" || lines.LastOrDefault() != "#EXT-X-ENDLIST")
            throw new InvalidDataException("只支持已结束的明文 HLS 点播。");
        var local = new StringBuilder();
        var segments = new List<Uri>();
        decimal seconds = 0, duration = 0;
        var ended = false;
        foreach (var line in lines)
        {
            if (ended)
                throw new InvalidDataException("结束标记后还有分片。");
            if (line.StartsWith('#'))
            {
                var tag = line.Split(':', 2)[0];
                switch (tag)
                {
                    case "#EXTINF":
                        if (duration > 0 || line.Length <= tag.Length || !decimal.TryParse(line[(tag.Length + 1)..].Split(',')[0],
                            NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out duration)
                            || duration is <= 0 or > 86400)
                            throw new InvalidDataException("HLS 分片时长无效。");
                        local.Append("#EXTINF:").Append(duration.ToString(CultureInfo.InvariantCulture)).AppendLine(",");
                        break;
                    case "#EXT-X-KEY" or "#EXT-X-SESSION-KEY":
                        throw new InvalidOperationException("暂不支持受保护的 HLS 视频。");
                    case "#EXT-X-STREAM-INF" or "#EXT-X-MAP" or "#EXT-X-BYTERANGE" or "#EXT-X-MEDIA"
                        or "#EXT-X-I-FRAMES-ONLY" or "#EXT-X-GAP" or "#EXT-X-PART" or "#EXT-X-SKIP":
                        throw new InvalidOperationException("此清单不属于完整的合轨 TS 点播。");
                    case "#EXTM3U" or "#EXT-X-DISCONTINUITY" or "#EXT-X-ENDLIST":
                        ended = tag == "#EXT-X-ENDLIST";
                        if (line != tag || ended && duration != 0)
                            throw new InvalidDataException("HLS 清单结构无效。");
                        local.AppendLine(tag);
                        break;
                    case "#EXT-X-VERSION" or "#EXT-X-TARGETDURATION" or "#EXT-X-MEDIA-SEQUENCE":
                        if (line.Length <= tag.Length || !long.TryParse(line.AsSpan(tag.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _))
                            throw new InvalidDataException("HLS 序号或时长无效。");
                        local.AppendLine(line);
                        break;
                }
                continue;
            }
            if (duration <= 0 || !Uri.TryCreate(source, line, out var uri))
                throw new InvalidDataException("HLS 分片地址或时长缺失。");
            segments.Add(CourseHttp.Asset(uri));
            local.AppendLine($"{segments.Count:D6}.ts");
            seconds += duration;
            duration = 0;
        }
        if (segments.Count == 0 || duration != 0 || !ended)
            throw new InvalidDataException("HLS 清单不完整。");
        return new(segments, local.ToString(), (long)Math.Ceiling(seconds));
    }
}
