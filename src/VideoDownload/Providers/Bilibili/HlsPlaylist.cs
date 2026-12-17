using System.Globalization;
using System.Text.RegularExpressions;

namespace VideoDownload.Providers.Bilibili;

internal record HlsInput(Uri Uri, MediaByteRange? Range);
internal record HlsSegment(HlsInput Input, decimal Seconds, HlsInput? Map, bool Discontinuity);
internal record HlsMedia(long Sequence, List<HlsSegment> Segments)
{
    public decimal Seconds => Segments.Sum(segment => segment.Seconds);
}
internal record HlsVariant(Uri Uri, int Width, int Height, long Rate, decimal Frames, string Codecs,
    string Range, string AudioGroup);
internal record HlsAudio(Uri? Uri, string Group, string Id, string Name, bool Default);
internal record HlsPlaylist(List<HlsVariant> Variants, List<HlsAudio> Audio, HlsMedia? Media)
{
    public static HlsPlaylist Parse(Uri source, string text)
    {
        var lines = text.TrimStart('\uFEFF').Split('\n').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
        if (lines.FirstOrDefault() != "#EXTM3U")
            throw new InvalidOperationException("站点没有返回有效的 HLS 播放列表。");
        if (lines.Any(line => line.StartsWith("#EXT-X-STREAM-INF:")))
            return Master(source, lines);
        return new([], [], MediaList(source, lines));
    }

    private static HlsPlaylist Master(Uri source, string[] lines)
    {
        List<HlsVariant> variants = [];
        List<HlsAudio> audio = [];
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith("#EXT-X-SESSION-KEY:"))
                Protection(Attributes(line));
            if (line.StartsWith("#EXT-X-MEDIA:"))
            {
                var attrs = Attributes(line);
                if (attrs.GetValueOrDefault("TYPE") != "AUDIO")
                    continue;
                var group = attrs.GetValueOrDefault("GROUP-ID", "");
                var name = attrs.GetValueOrDefault("NAME", "");
                if (group.Length == 0 || name.Length == 0)
                    throw new InvalidOperationException("HLS 音轨缺少可用标识。");
                audio.Add(new(attrs.TryGetValue("URI", out var raw) ? Address(source, raw) : null,
                    group, group + ":" + name, name, attrs.GetValueOrDefault("DEFAULT") == "YES"));
            }
            if (!line.StartsWith("#EXT-X-STREAM-INF:"))
                continue;
            var values = Attributes(line);
            if (++i >= lines.Length || lines[i].StartsWith('#'))
                throw new InvalidOperationException("HLS 变体缺少媒体列表地址。");
            var resolution = values.GetValueOrDefault("RESOLUTION", "").Split('x');
            var width = resolution.Length == 2 ? Number(resolution[0]) : 0;
            var height = resolution.Length == 2 ? Number(resolution[1]) : 0;
            variants.Add(new(Address(source, lines[i]), (int)Math.Clamp(width, 0, int.MaxValue),
                (int)Math.Clamp(height, 0, int.MaxValue), Number(values.GetValueOrDefault("BANDWIDTH", "")),
                Decimal(values.GetValueOrDefault("FRAME-RATE", "")), values.GetValueOrDefault("CODECS", ""),
                values.GetValueOrDefault("VIDEO-RANGE", "SDR") is "PQ" or "HLG" ? "HDR" : "SDR",
                values.GetValueOrDefault("AUDIO", "")));
        }
        return new(variants, audio, null);
    }

    private static HlsMedia MediaList(Uri source, string[] lines)
    {
        if (!lines.Contains("#EXT-X-ENDLIST"))
            throw new InvalidOperationException("该 HLS 播放列表尚未结束，请等待回放就绪。");
        if (lines.Contains("#EXT-X-I-FRAMES-ONLY"))
            throw new InvalidOperationException("HLS 列表只包含关键帧，无法保存完整媒体。");
        HlsInput? map = null;
        HlsInput? prior = null;
        var duration = 0m;
        var sequence = 0L;
        var discontinuity = false;
        var ended = false;
        string? range = null;
        List<HlsSegment> segments = [];
        foreach (var line in lines.Skip(1))
        {
            var value = line.Contains(':') ? line[(line.IndexOf(':') + 1)..] : "";
            var tag = line.Split(':', 2)[0];
            if (line[0] != '#')
            {
                if (ended || duration <= 0)
                    throw new InvalidOperationException("HLS 分片缺少有效时长或位于清单尾部之后。");
                var uri = Address(source, line);
                var input = new HlsInput(uri, range == null ? null : ByteRange(range, uri, prior));
                segments.Add(new(input, duration, map, discontinuity));
                prior = input;
                duration = 0;
                range = null;
                discontinuity = false;
                continue;
            }
            switch (tag)
            {
                case "#EXT-X-ENDLIST":
                    ended = true;
                    break;
                case "#EXT-X-MEDIA-SEQUENCE":
                    sequence = Number(value);
                    break;
                case "#EXTINF":
                    if (duration > 0)
                        throw new InvalidOperationException("HLS 列表中有缺失的分片。");
                    duration = Decimal(value.Split(',', 2)[0]);
                    break;
                case "#EXT-X-DISCONTINUITY":
                    discontinuity = true;
                    break;
                case "#EXT-X-BYTERANGE":
                    range = value;
                    break;
                case "#EXT-X-MAP":
                    var attributes = Attributes(line);
                    var init = Address(source, attributes.GetValueOrDefault("URI", ""));
                    map = new(init, attributes.TryGetValue("BYTERANGE", out var size)
                        ? ByteRange(size, init, map) : null);
                    break;
                case "#EXT-X-KEY":
                    Protection(Attributes(line));
                    break;
                case "#EXT-X-GAP":
                    throw new InvalidOperationException("HLS 点播列表标记了缺失片段。");
                case "#EXT-X-DEFINE":
                case "#EXT-X-SKIP":
                    throw new InvalidOperationException("此 HLS 清单需要当前不支持的扩展。");
            }
        }
        if (duration > 0 || range != null || segments.Count == 0)
            throw new InvalidOperationException("HLS 点播列表不完整或不含媒体。");
        return new(sequence, segments);
    }

    private static Uri Address(Uri source, string value) =>
        value.Length > 0 && !value.Contains("{$", StringComparison.Ordinal) && Uri.TryCreate(source, value, out var address)
            ? BiliApi.Asset(address.AbsoluteUri)
            : throw new InvalidOperationException("HLS 资源地址无效。");

    private static void Protection(Dictionary<string, string> values)
    {
        var method = values.GetValueOrDefault("METHOD");
        if (method == "NONE")
            return;
        if (method == "AES-128" && values.GetValueOrDefault("KEYFORMAT", "identity") == "identity")
            throw new InvalidOperationException("当前 HLS 点播使用 AES-128 加密，尚无通过验证的授权密钥流程。");
        throw new InvalidOperationException("该 HLS 点播受 DRM 或未知加密保护。");
    }

    private static MediaByteRange ByteRange(string value, Uri uri, HlsInput? previous)
    {
        var split = value.Split('@', 2);
        var length = Number(split[0]);
        var offset = split.Length == 2 ? Number(split[1], -1)
            : previous?.Uri == uri && previous.Range is { } prior ? checked(prior.End + 1) : -1;
        if (length <= 0 || offset < 0 || length - 1 > long.MaxValue - offset)
            throw new InvalidOperationException("HLS 字节范围无效或缺少同资源的上一个范围。");
        return new(offset, length);
    }

    private static Dictionary<string, string> Attributes(string line)
    {
        var value = line[(line.IndexOf(':') + 1)..];
        return Regex.Matches(value, "([A-Z0-9-]+)=(?:\"([^\"]*)\"|([^,]+))(?:,|$)")
            .Cast<Match>().GroupBy(m => m.Groups[1].Value)
            .ToDictionary(g => g.Key, g =>
            {
                var match = g.First();
                return match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
            });
    }

    private static long Number(string value, long fallback = 0) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : fallback;

    private static decimal Decimal(string value) =>
        decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ? number : 0;
}
