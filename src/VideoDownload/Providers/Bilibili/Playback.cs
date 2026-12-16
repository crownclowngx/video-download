namespace VideoDownload.Providers.Bilibili;

/// <summary>
/// 媒体候选。Size 在 DASH 中可能是估算值，传统分段则取接口给出的精确大小。
/// </summary>
internal record Track(string Id, string Codec, string Range, int Height, long Size, Uri[] Urls);

/// <summary>
/// 一次播放响应的短期快照。DASH 轨道供选择，传统分段按原顺序全部下载。
/// 此对象包括临时地址，只在本次预检或执行期间使用。
/// </summary>
internal record Playback(
    List<Track> Video,
    List<Track> Audio,
    List<Track> Segments,
    long Seconds,
    bool More
)
{
    /// <summary>
    /// 兼容普通投稿与剧集的响应包装。先排除受限媒体和试看，再构建可选轨道。
    /// 视频时长与原目录明显不符时中止，避免误把短片交付为完整作品。
    /// </summary>
    public static Playback Parse(JsonObject response, Part part)
    {
        var data = response["video_info"] as JsonObject ?? response;
        static void Validate(JsonNode node)
        {
            if (node.Flag("is_preview") || node.Flag("is_preview_video"))
                throw new InvalidOperationException("当前仅有试看内容，无法保存完整视频。");
            if (
                node.Flag("is_drm")
                || node.Flag("drm")
                || node.Flag("area_limit")
                || node["rights"].Flag("is_drm")
                || node["rights"].Flag("area_limit")
            )
                throw new InvalidOperationException("该资源受保护或有地区限制。");
        }
        Validate(response);
        Validate(data);
        var seconds = data.N("timelength") / 1000;
        if (seconds == 0)
            seconds = data["dash"].N("duration");
        if (part.Seconds > 0 && seconds > 0 && seconds < part.Seconds * .94 - 2)
            throw new InvalidOperationException("媒体时长不完整，可能仅提供试看。");
        var result = new Playback(
            [],
            [],
            [],
            seconds > 0 ? seconds : part.Seconds,
            data.Rows("support_formats").Any(n => n.Flag("need_login") || n.Flag("need_vip"))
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
            if (size == 0)
                size = n.N("bandwidth") * result.Seconds / 8;
            return new(
                $"{n.N("id")}-{n.S("codecs")}-{n.N("bandwidth")}",
                codec,
                range,
                audio ? 0 : (int)Math.Min(n.N("width"), n.N("height")),
                size,
                Urls(n)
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
                        data.S("format"),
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
    /// 自动音频优先使用与默认封装兼容的 AAC。没有匹配结果时返回可解释错误，由用户决定是否调整。
    /// </summary>
    public List<Track> Select(Options o)
    {
        if (Segments.Count > 0)
        {
            if (
                o.MaxHeight > 0 && (Segments[0].Height <= 0 || Segments[0].Height > o.MaxHeight)
                || o.Codec != ""
                || o.Audio != ""
                || o.Range != ""
            )
                throw new InvalidOperationException("当前分段格式不满足指定参数，请调整选项。");
            return Segments;
        }
        var picked = new List<Track>();
        if (o.Mode != MediaMode.Audio)
        {
            var v = Video
                .Where(t =>
                    (o.MaxHeight == 0 || t.Height > 0 && t.Height <= o.MaxHeight)
                    && (o.Codec == "" || t.Codec == o.Codec)
                    && (o.Range == "" || t.Range == o.Range)
                )
                .OrderByDescending(t => t.Height)
                .ThenBy(t => t.Range != "SDR")
                .ThenBy(t => t.Codec != "AVC")
                .ThenByDescending(t => t.Size)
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
            var a = Audio
                .Where(t => o.Audio == "" ? t.Codec == "AAC" : t.Codec == o.Audio)
                .OrderByDescending(t => t.Size)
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
