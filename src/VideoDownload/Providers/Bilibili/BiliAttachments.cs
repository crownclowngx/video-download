using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using VideoDownload.Infrastructure.Media;

namespace VideoDownload.Providers.Bilibili;

/// <summary>
/// 把 B 站播放器的字幕、弹幕和章节响应转换为本地文件内容。
/// 输入是已经取回的站点响应，输出是文本或通用 MediaChapter，下载与权限由调用方处理。
/// </summary>
internal static class BiliAttachments
{
    /// <summary>保存归一化后的开始、结束毫秒值和正文，供字幕和章节使用。</summary>
    private record Cue(long From, long To, string Text);

    /// <summary>按站点的秒值解析毫秒。无效、负值或异常大的时间返回 -1，随后从时间轴过滤。</summary>
    private static long Milliseconds(string value) =>
        decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
        && seconds is >= 0 and <= 31536000 ? (long)decimal.Round(seconds * 1000) : -1;

    /// <summary>提取有效区间并按开始时间排序。text 指定响应里承载字幕正文或章节标题的字段。</summary>
    private static IEnumerable<Cue> Timed(IEnumerable<JsonObject> rows, string text) =>
        rows.Select(row => new Cue(Milliseconds(row.S("from")), Milliseconds(row.S("to")), row.S(text)))
            .Where(c => c.From >= 0 && c.To > c.From && c.Text.Length > 0)
            .OrderBy(c => c.From);

    /// <summary>生成 SRT 的毫秒时间戳或 ASS 的百分秒时间戳，小时按总时长计算。</summary>
    private static string Timestamp(long ms, bool ass = false)
    {
        var time = TimeSpan.FromMilliseconds(ms);
        return ass
            ? FormattableString.Invariant($"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds / 10:00}")
            : FormattableString.Invariant($"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00},{time.Milliseconds:000}");
    }

    /// <summary>从播放器已提供的章节列表提取时间与标题，空列表表示当前资源没有可用章节。</summary>
    public static List<MediaChapter> Chapters(JsonObject player) =>
        Timed(player.Rows("view_points"), "content")
            .Select(c => new MediaChapter(c.From, c.To, c.Text)).ToList();

    /// <summary>把与媒体内嵌共用的章节数据渲染为一行一章的独立文本文件。</summary>
    public static string ChapterText(IEnumerable<MediaChapter> chapters) =>
        string.Join(Environment.NewLine, chapters.Select(c =>
            $"{Timestamp(c.StartMs)} --> {Timestamp(c.EndMs)}  {c.Title}")) + Environment.NewLine;

    private const string AssHeader = """
        [Script Info]
        ScriptType: v4.00+
        PlayResX: 1920
        PlayResY: 1080
        WrapStyle: 2

        [V4+ Styles]
        Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
        Style: Default,Microsoft YaHei,42,&H00FFFFFF,&H00FFFFFF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,20,20,30,1

        [Events]
        Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
        """;

    /// <summary>将站点正文作为普通字幕处理，转换换行并隔离可能被 ASS 播放器当作样式指令的符号。</summary>
    private static string AssText(string text) => text.Replace("\\", "＼").Replace("{", "｛")
        .Replace("}", "｝").ReplaceLineEndings(@"\N");

    /// <summary>生成一条 ASS 事件。最短保留一百分秒，避免短区间格式化后变成零长度。</summary>
    private static string Dialogue(long start, long end, string text) =>
        $"Dialogue: 0,{Timestamp(start, true)},{Timestamp(Math.Max(start + 10, end), true)},Default,,0,0,0,,{text}";

    /// <summary>
    /// 根据 format 输出 SRT、ASS 或原始 JSON。三种格式都先确认响应确实包含有效字幕，避免将站点错误页写成成品。
    /// 原始 JSON 保留接口的字段和时间，SRT 与 ASS 则使用归一化后的时间轴。
    /// </summary>
    public static string Subtitle(string json, string format)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("字幕响应无效。");
        var cues = Timed(root.Rows("body"), "content").ToArray();
        if (cues.Length == 0)
            throw new InvalidDataException("字幕没有有效时间轴。");
        if (format == "json")
            return json;
        var output = new StringBuilder();
        if (format == "ass")
        {
            output.AppendLine(AssHeader);
            foreach (var cue in cues)
                output.AppendLine(Dialogue(cue.From, cue.To, AssText(cue.Text)));
        }
        else
        {
            for (int i = 0; i < cues.Length; i++)
            {
                var cue = cues[i];
                output.AppendLine((i + 1).ToString(CultureInfo.InvariantCulture))
                    .AppendLine($"{Timestamp(cue.From)} --> {Timestamp(cue.To)}")
                    .AppendLine(cue.Text).AppendLine();
            }
        }
        return output.ToString();
    }

    /// <summary>
    /// 校验站点提供的弹幕 XML，并在选择 ASS 时生成可播放的时间、颜色、位置和移动指令。
    /// 模式 1–6 映射为常规滚动或固定字幕。空弹幕池会生成合法的空 XML 或无事件 ASS。
    /// </summary>
    public static string Danmaku(string xml, string format)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = 16 * 1024 * 1024,
        });
        var root = XDocument.Load(reader).Root;
        if (root?.Name != "i")
            throw new InvalidDataException("站点未返回可用的弹幕 XML。");
        if (format != "ass")
            return xml;

        var output = new StringBuilder().AppendLine(AssHeader);
        var items = root.Elements("d").Select(row =>
        {
            var fields = ((string?)row.Attribute("p") ?? "").Split(',');
            return (Fields: fields, Time: Milliseconds(fields[0]), Text: row.Value);
        }).Where(row => row.Fields.Length >= 4 && row.Time >= 0).OrderBy(row => row.Time);
        const int lanes = 18;
        var occupied = new long[lanes];
        foreach (var item in items)
        {
            if (!int.TryParse(item.Fields[1], out var mode) || mode is not (1 or 2 or 3 or 4 or 5 or 6))
                continue;
            if (!int.TryParse(item.Fields[2], out int font))
                font = 25;
            var scale = Math.Clamp(font, 12, 42) * 2;
            if (!uint.TryParse(item.Fields[3], out var color))
                color = 0xFFFFFF;
            var bgr = (color & 255) << 16 | color & 0xFF00 | (color >> 16) & 255;
            // 轨道优先复用已空闲的行。弹幕密集时复用最早释放的行，保持原始播放时间。
            var lane = Array.FindIndex(occupied, end => end <= item.Time);
            if (lane < 0)
                lane = Array.IndexOf(occupied, occupied.Min());
            var duration = mode is 4 or 5 ? 4000 : 8000;
            occupied[lane] = item.Time + (mode is 4 or 5 ? duration : 2200);
            var y = mode == 4 ? 1010 - lane * 42 : 35 + lane * 42;
            var width = Math.Clamp(item.Text.Length, 1, 160) * scale;
            var position = mode switch
            {
                4 or 5 => $@"\an8\pos(960,{y})",
                6 => $@"\an7\move({-width},{y},1920,{y})",
                _ => $@"\an7\move(1920,{y},{-width},{y})",
            };
            output.AppendLine(Dialogue(item.Time, item.Time + duration,
                $@"{{{position}\fs{scale}\c&H{bgr:X6}&}}" + AssText(item.Text)));
        }
        return output.ToString();
    }
}
