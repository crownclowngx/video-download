using System.Globalization;

namespace VideoDownload.Providers.Bilibili;

/// <summary>
/// 媒体候选。DASH 的 Size 可按码率估算，调用方用 Estimated 区分精确长度。
/// Height 用于画质上限比较，Width 和 PixelHeight 保存原始宽高供 FFprobe 核验。
/// Urls 是本次响应中的主备地址，范围仅限本次预检和执行。
/// </summary>
internal record Track(string Id, string Codec, string Range, int Height, long Size, Uri[] Urls,
    decimal FrameRate = 0, long Bitrate = 0, string Label = "", bool Estimated = false,
    int Width = 0, int PixelHeight = 0);

/// <summary>
/// 一次播放响应的短期快照。DASH 轨道供选择，传统分段按原顺序全部下载。
/// 此对象包括临时地址，只在本次预检或执行期间使用。
/// </summary>
internal record Playback(
    List<Track> Video,
    List<Track> Audio,
    List<Track> Segments,
    long Seconds,
    bool LoginQuality,
    bool VipQuality
)
{
    /// <summary>
    /// 兼容普通投稿与剧集的响应包装。先排除受限媒体和试看，再构建可选轨道。
    /// 视频时长与原目录明显不符时中止，避免误把短片交付为完整作品。
    /// </summary>
    internal static bool IsPreview(JsonNode? node) => node.Flag("is_preview") || node.Flag("is_preview_video")
        || node.Flag("is_ugc_pay_preview") || node.Flag("is_trial") || node.Flag("is_audition");

    internal static void CheckRestrictions(JsonNode? node, bool preview = false)
    {
        if (!preview && IsPreview(node))
            throw new InvalidOperationException("当前仅有试看内容，无法保存完整视频。");
        if (node.Flag("is_drm") || node.Flag("drm") || (node?["rights"]).Flag("is_drm"))
            throw new InvalidOperationException("该资源受 DRM 保护。");
        if (node.Flag("area_limit") || (node?["rights"]).Flag("area_limit"))
            throw new InvalidOperationException("该资源有地区限制。");
        if (!(preview && IsPreview(node)) && (node.Flag("need_pay") || (node?["rights"]).Flag("need_pay")))
            throw new InvalidOperationException("当前账号未取得该资源的付费观看权限。");
    }

    public static Playback Parse(JsonObject response, Part part)
    {
        var data = response["video_info"] as JsonObject ?? response;
        var preview = part.Source == BiliSource.CoursePreview;
        if (preview && !IsPreview(data) && !IsPreview(response) && !IsPreview(response["play_view_business_info"]))
            throw new InvalidOperationException("试看入口已变化，请重新解析课程并确认课时。");
        void Validate(JsonNode? node) => CheckRestrictions(node, preview);
        // 剧集的访问限制可能在播放业务信息中，媒体字段则主要描述轨道和时长。
        Validate(response);
        Validate(response["play_view_business_info"]);
        Validate(data);
        var seconds = data.N("timelength") / 1000;
        if (seconds == 0)
            seconds = data["dash"].N("duration");
        if (preview && (seconds == 0 || part.Seconds > 0 && Math.Abs(part.Seconds - seconds) > 3))
            throw new InvalidOperationException("站点未返回可核对的试看时长。");
        if (part.Seconds > 0 && seconds > 0 && seconds < part.Seconds * .94 - 2)
            throw new InvalidOperationException("媒体时长不完整，可能仅提供试看。");
        var formats = data.Rows("support_formats").ToArray();
        var result = new Playback(
            [],
            [],
            [],
            seconds > 0 ? seconds : part.Seconds,
            formats.Any(n => n.Flag("need_login")),
            formats.Any(n => n.Flag("need_vip"))
        );
        // 不同响应版本的字段命名有差异。逐个筛选主备地址，一个无效镜像不应使正常来源失效。
        static Uri[] Urls(JsonObject n)
        {
            var urls = new List<string> { n.S("baseUrl"), n.S("base_url"), n.S("url") };
            foreach (var key in new[] { "backupUrl", "backup_url" })
                if (n[key] is JsonArray a)
                    urls.AddRange(a.OfType<JsonValue>().Select(v => v.ToString()));
            List<Uri> accepted = [];
            foreach (var url in urls.Where(s => s.Length > 0).Distinct())
            {
                try
                {
                    accepted.Add(BiliApi.Asset(url));
                }
                catch (InvalidOperationException)
                {
                    // 忽略当前不支持的镜像，继续检查其他备用地址。
                }
            }
            return accepted.ToArray();
        }

        // 清晰度、编码和动态范围是不同维度。竖屏视频使用较短边作为画质上限的比较值。
        Track Read(JsonObject n, bool audio)
        {
            Validate(n);
            var codec = n.S("codecs").ToLowerInvariant().Split('.')[0] switch
            {
                "avc1" or "avc3" => "AVC",
                "hev1" or "hvc1" or "dvh1" or "dvhe" => "HEVC",
                "av01" => "AV1",
                "flac" => "FLAC",
                "ec-3" or "eac3" => "E-AC-3",
                "mp4a" => "AAC",
                _ => n.N("codecid") switch
                {
                    7 => "AVC",
                    12 => "HEVC",
                    13 => "AV1",
                    _ => "未知",
                },
            };
            var range = n.N("id") switch
            {
                125 => "HDR",
                126 => "Dolby Vision",
                _ => "SDR",
            };
            var size = n.N("size");
            var bitrate = n.N("bandwidth");
            var estimate = size <= 0;
            if (estimate && bitrate > 0 && result.Seconds > 0 && bitrate <= long.MaxValue / result.Seconds)
                size = bitrate * result.Seconds / 8;
            var variant = n.S("track_id");
            return new(
                $"{n.N("id")}-{n.S("codecs")}-{bitrate}" + (variant.Length == 0 ? "" : "-" + variant),
                codec,
                range,
                audio ? 0 : (int)Math.Min(n.N("width"), n.N("height")),
                size,
                Urls(n),
                Frames(n.S("frame_rate") is { Length: > 0 } fps ? fps : n.S("frameRate")),
                bitrate,
                n.S("title") is { Length: > 0 } title ? title : n.S("lang"),
                estimate,
                (int)n.N("width"),
                (int)n.N("height")
            );
        }
        // 将普通音轨与独立返回的高规格音轨合并到同一候选列表，由选择策略决定取舍。
        var dash = data["dash"];
        foreach (var n in dash.Rows("video"))
            result.Video.Add(Read(n, false));
        foreach (var n in dash.Rows("audio").Concat(dash?["dolby"].Rows("audio") ?? []))
            result.Audio.Add(Read(n, true));
        if (dash?["flac"]?["audio"] is JsonObject flac)
            result.Audio.Add(Read(flac, true));
        if (result.Video.Count + result.Audio.Count == 0)
        {
            // 分段清单必须从第一段连续开始，所有片段均有长度和时长。最后再核对总时长。
            long duration = 0;
            foreach (var n in data.Rows("durl").OrderBy(n => n.N("order")))
            {
                Validate(n);
                if (
                    n.N("order") != result.Segments.Count + 1
                    || n.N("size") <= 0
                    || n.N("length") <= 0
                )
                    throw new InvalidOperationException("媒体分段缺失或无效。");
                duration += n.N("length");
                result.Segments.Add(
                    new(
                        $"{data.N("quality")}-{n.N("order")}-{n.N("length")}",
                        data.N("video_codecid") switch { 7 => "AVC", 12 => "HEVC", 13 => "AV1", _ => "" },
                        "SDR",
                        QualityHeight(data.N("quality")),
                        n.N("size"),
                        Urls(n)
                    )
                );
            }
            if (
                result.Segments.Count == 0
                || result.Seconds > 0 && Math.Abs(duration / 1000 - result.Seconds) > 3
            )
                throw new InvalidOperationException("未找到完整的可用媒体流。");
        }
        return result;
    }

    /// <summary>
    /// 把整帧、十进制和分数帧率统一为三位小数，例如 30000/1001 对应 29.970。
    /// 返回零表示接口没有提供有效值，选择器将其作为自动选项处理。
    /// </summary>
    private static decimal Frames(string value)
    {
        var values = value.Split('/', 2);
        if (!decimal.TryParse(values[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var fps))
            return 0;
        if (values.Length == 2)
        {
            if (!decimal.TryParse(values[1], NumberStyles.None, CultureInfo.InvariantCulture, out var scale) || scale <= 0)
                return 0;
            fps /= scale;
        }
        return fps is > 0 and <= 1000 ? decimal.Round(fps, 3) : 0;
    }

    /// <summary>根据实际选中的音轨确定独立文件后缀。预检和执行使用相同规则。</summary>
    public static string AudioExtension(string codec) => codec switch
    {
        "FLAC" => "flac",
        "MP3" => "mp3",
        "E-AC-3" => "eac3",
        _ => "m4a",
    };

    /// <summary>
    /// 给出当前模式和容器能使用的音频候选。MP4 路径允许 AAC 与 E-AC-3，
    /// FLAC 可封装到 MKV，也可以作为独立音频保存。
    /// </summary>
    public IEnumerable<Track> AvailableAudio(MediaOptions options) =>
        Audio.Where(t => t.Urls.Length > 0
            && t.Codec is "AAC" or "FLAC" or "E-AC-3"
            && (options.Mode == MediaMode.Audio || options.Container == "MKV" || t.Codec != "FLAC"));

    private static int QualityHeight(long q) =>
        q switch
        {
            6 => 240,
            16 => 360,
            32 => 480,
            64 or 74 => 720,
            80 or 112 or 116 => 1080,
            120 or 125 or 126 => 2160,
            127 => 4320,
            _ => 0,
        };

    /// <summary>
    /// 选择符合用户意图的媒体。清晰度只设上限，显式指定的编码或动态范围必须满足。
    /// 合并音视频时自动音频优先 AAC，独立音频按可用码率排序。显式参数生效后无匹配项时，
    /// 抛出可展示的错误，由选择器允许调整或跳过。分段模式返回从首段开始的完整有序清单。
    /// </summary>
    public List<Track> Select(MediaOptions o)
    {
        if (Segments.Count > 0)
        {
            if (
                o.QualityLimit > 0 && (Segments[0].Height <= 0 || Segments[0].Height > o.QualityLimit)
                || o.Mode != MediaMode.Audio && o.Codec != "" && o.Codec != Segments[0].Codec
                || o.Audio != ""
                || o.Range is not ("" or "SDR")
                || o.FrameRate > 0 || o.AudioBitrate > 0 || o.AudioTrack != ""
                || Segments.Any(t => t.Urls.Length == 0)
            )
                throw new InvalidOperationException("当前分段格式不满足指定参数，请调整选项。");
            return Segments;
        }
        var picked = new List<Track>();
        if (o.Mode != MediaMode.Audio)
        {
            var v = Video
                .Where(t =>
                    t.Urls.Length > 0 && t.Codec is "AVC" or "HEVC" or "AV1"
                    && (o.QualityLimit == 0 || t.Height > 0 && t.Height <= o.QualityLimit)
                    && (o.Codec == "" || t.Codec == o.Codec)
                    && (o.Range == "" || t.Range == o.Range)
                    && (o.FrameRate == 0 || t.FrameRate == o.FrameRate)
                )
                .OrderByDescending(t => t.Height)
                .ThenBy(t => t.Range != "SDR")
                .ThenBy(t => t.Codec != "AVC")
                .ThenByDescending(t => t.FrameRate)
                .ThenByDescending(t => t.Bitrate)
                .ThenBy(t => t.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            picked.Add(
                v
                    ?? throw new InvalidOperationException(
                        "没有符合当前清晰度、动态范围或编码的画面。"
                    )
            );
        }
        if (o.Mode != MediaMode.Video)
        {
            var a = AvailableAudio(o)
                .Where(t => (o.Audio == "" || t.Codec == o.Audio)
                    && (o.AudioBitrate <= 0 || t.Bitrate == o.AudioBitrate)
                    && (o.AudioTrack == "" || t.Id == o.AudioTrack))
                .OrderBy(t => o.Mode != MediaMode.Audio && t.Codec != "AAC")
                .ThenByDescending(t => t.Bitrate)
                .ThenBy(t => t.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            picked.Add(
                a ?? throw new InvalidOperationException("未找到相符音轨，请调整音质或改选仅视频。")
            );
        }
        if (picked.Any(t => t.Urls.Length == 0))
            throw new InvalidOperationException("未取得有效媒体地址。");
        return picked;
    }
}
