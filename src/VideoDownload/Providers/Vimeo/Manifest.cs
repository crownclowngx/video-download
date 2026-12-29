using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace VideoDownload.Providers.Vimeo;

internal sealed record Part(Uri Address, decimal Duration, long Start = 0, long? Length = null);
internal sealed record Rendition(long Sequence, Part? Init, List<Part> Parts)
{
    public decimal Seconds => Parts.Sum(p => p.Duration);
    public IEnumerable<Part> AllParts => Init == null ? Parts : Parts.Prepend(Init);
}

internal sealed record Manifest(Rendition Picture, Rendition? Sound, int Width, int Height)
{
    public IEnumerable<Rendition> Inputs => Sound == null ? [Picture] : [Picture, Sound];
    public long Seconds => Math.Max(1, (long)Math.Round(Picture.Seconds));
    public long? EstimatedBytes { get; private init; }

    // 只有每个输入（含初始化段）都给出了范围，才能在传输前确定字节总数。
    public (int Count, long? Bytes) TransferSize()
    {
        int count = 0;
        long? bytes = 0;
        foreach (var part in Inputs.SelectMany(input => input.AllParts))
        {
            count++;
            bytes = checked(bytes + part.Length);
        }
        return (count, bytes);
    }

    public void Check(double expected)
    {
        foreach (var input in Inputs)
        {
            if (input.Parts.Count is 0 or > 10000 || input.Sequence > long.MaxValue - input.Parts.Count
                || input.Parts.Any(p => p.Duration <= 0 || p.Duration > 86400)
                || input.Parts.Select(p => (p.Address, p.Start, p.Length)).Distinct().Count() != input.Parts.Count
                || Math.Abs((double)input.Seconds - expected) > Math.Max(0.5, expected * .01)
                || Math.Abs(input.Seconds - Picture.Seconds) > 0.5m)
                throw Invalid();
            // 同一对象内仅接受按顺序且不重叠的范围。整对象不得再次作为初始化段或媒体范围。
            var ends = new Dictionary<Uri,long>();
            foreach (var part in input.AllParts)
            {
                if (ends.TryGetValue(part.Address, out var end) && (part.Length == null || part.Start < end))
                    throw Invalid();
                ends[part.Address] = part.Length is { } size ? checked(part.Start + size) : long.MaxValue;
            }
        }
    }

    private static InvalidDataException Invalid() => new("点播清单结构、时长、顺序或保护状态不符合要求。");
    private static long Number(string? text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : throw Invalid();

    internal static (int Width, int Height) AvcSize(string text, int limit)
    {
        var sizes = from line in Lines(text)
                    where line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)
                    let attributes = Attributes(line)
                    let codecs = attributes.GetValueOrDefault("CODECS")?.Split(',') ?? []
                    where codecs.Any(c => c.StartsWith("avc1.", StringComparison.Ordinal)) && codecs.Contains("mp4a.40.2")
                    let size = attributes.GetValueOrDefault("RESOLUTION")?.Split('x')
                    where size is { Length: 2 }
                    let width = checked((int)Number(size[0]))
                    let height = checked((int)Number(size[1]))
                    let quality = Math.Min(width, height)
                    where quality > 0 && (limit == 0 || quality <= limit)
                    orderby quality descending
                    select (width, height);
        return sizes.FirstOrDefault() is (> 0, > 0) result ? result : throw Invalid();
    }

    public static async Task<Manifest> Hls(Uri uri, string text, Func<Uri,Task<(Uri Address, string Content)>> read,
        int width, int height)
    {
        var lines = Lines(text);
        if (!lines.Any(l => l.StartsWith("#EXT-X-STREAM-INF:")))
            return new(Media(uri, lines), null, width, height);
        var variants = lines.Select((l,i) => (l,i)).Where(p => p.l.StartsWith("#EXT-X-STREAM-INF:"))
            .Select(p => (Attrs: Attributes(p.l), Index: p.i + 1))
            .Where(p => p.Attrs.GetValueOrDefault("RESOLUTION") == $"{width}x{height}"
                && p.Attrs.GetValueOrDefault("CODECS") is { } codecs && codecs.Contains("avc1.")
                && codecs.Contains("mp4a.40.2")).ToArray();
        if (variants.Length == 0) throw Invalid();
        var chosen = variants[0];
        if (chosen.Index >= lines.Length || lines[chosen.Index].StartsWith('#')) throw Invalid();
        async Task<Rendition> Child(string relative)
        {
            var (url, content) = await read(new Uri(uri, relative));
            return Media(url, Lines(content));
        }
        var video = await Child(lines[chosen.Index]);
        Rendition? audio = null;
        if (chosen.Attrs.TryGetValue("AUDIO", out var group))
        {
            var row = lines.Where(l => l.StartsWith("#EXT-X-MEDIA:")).Select(Attributes)
                .Where(a => a.GetValueOrDefault("TYPE") == "AUDIO" && a.GetValueOrDefault("GROUP-ID") == group)
                .OrderByDescending(a => a.GetValueOrDefault("DEFAULT") == "YES").FirstOrDefault();
            if (row?.GetValueOrDefault("URI") is not { } sound) throw Invalid();
            audio = await Child(sound);
        }
        // 主清单的组合码率涵盖音轨。只用来估算空间，不作为断点版本或实际传输大小。
        var rate = chosen.Attrs.GetValueOrDefault("AVERAGE-BANDWIDTH") ?? chosen.Attrs.GetValueOrDefault("BANDWIDTH");
        long? estimate = long.TryParse(rate, NumberStyles.None, CultureInfo.InvariantCulture, out var bits) && bits > 0
            ? checked((long)Math.Ceiling(Math.Max(video.Seconds, audio?.Seconds ?? 0) * bits / 8)) : null;
        return new(video, audio, width, height) { EstimatedBytes = estimate };
    }

    private static string[] Lines(string text)
    {
        var rows = text.TrimStart('\uFEFF').Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (rows.FirstOrDefault() != "#EXTM3U" || rows.Any(l => l.StartsWith("#EXT-X-KEY")
            || l.StartsWith("#EXT-X-SESSION-KEY") || l.Contains("{$"))) throw Invalid();
        return rows;
    }

    private static Dictionary<string,string> Attributes(string line) =>
        Regex.Matches(line, "([A-Z0-9-]+)=(\"[^\"]*\"|[^,]*)(?:,|$)", RegexOptions.NonBacktracking)
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value.Trim('"'));

    private static Rendition Media(Uri source, string[] rows)
    {
        if (rows[^1] != "#EXT-X-ENDLIST") throw Invalid();
        long? sequence = null;
        Part? init = null;
        decimal duration = 0;
        string? slice = null;
        List<Part> parts = [];
        Part Locate(string raw, string? range, decimal seconds)
        {
            var uri = new Uri(source, raw);
            if (range == null) return new(uri, seconds);
            var fields = range.Split('@', 2);
            long size = Number(fields[0]);
            var prior = parts.LastOrDefault();
            long start = fields.Length == 2 ? Number(fields[1]) :
                prior?.Address == uri && prior.Length != null ? checked(prior.Start + prior.Length.Value) : throw Invalid();
            if (size == 0 || size > long.MaxValue - start) throw Invalid();
            return new(uri, seconds, start, size);
        }
        foreach (var row in rows[1..^1])
        {
            if (!row.StartsWith('#'))
            {
                if (duration <= 0) throw Invalid();
                if (parts.Count >= 10000) throw Invalid();
                parts.Add(Locate(row, slice, duration));
                duration = 0;
                slice = null;
                continue;
            }
            var tag = row.Split(':', 2);
            var value = tag.Length == 2 ? tag[1] : "";
            switch (tag[0])
            {
                case "#EXT-X-MEDIA-SEQUENCE" when parts.Count == 0 && sequence == null:
                    sequence = Number(value);
                    break;
                case "#EXT-X-MAP" when parts.Count == 0 && init == null:
                    var attrs = Attributes(row);
                    init = Locate(attrs.GetValueOrDefault("URI") ?? throw Invalid(), attrs.GetValueOrDefault("BYTERANGE"), 0);
                    break;
                case "#EXTINF" when duration == 0:
                    if (!decimal.TryParse(value.Split(',')[0], NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out duration) || duration <= 0) throw Invalid();
                    break;
                case "#EXT-X-BYTERANGE" when slice == null: slice = value; break;
                case "#EXT-X-PLAYLIST-TYPE" when value == "VOD":
                case "#EXT-X-TARGETDURATION" or "#EXT-X-INDEPENDENT-SEGMENTS" or "#EXT-X-VERSION":
                    break;
                default: if (row.StartsWith("#EXT")) throw Invalid(); break;
            }
        }
        if (duration != 0 || slice != null) throw Invalid();
        return new(sequence ?? 0, init, parts);
    }

    public static Manifest Dash(Uri source, string text, int width, int height)
    {
        using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 2_097_152 });
        var root = XElement.Load(reader);
        XNamespace ns = "urn:mpeg:dash:schema:mpd:2011";
        if (root.Name != ns + "MPD" || (string?)root.Attribute("type") != "static"
            || root.Elements(ns + "Period").Count() != 1 || root.Descendants().Any(e =>
                e.Name.LocalName is "ContentProtection" or "SegmentBase" or "SegmentList"
                || e.Attributes().Any(a => a.Name.LocalName == "href"))) throw Invalid();
        var period = root.Element(ns + "Period")!;
        var seconds = (decimal)XmlConvert.ToTimeSpan((string?)root.Attribute("mediaPresentationDuration")
            ?? throw Invalid()).TotalSeconds;
        if (seconds <= 0 || period.Attribute("start") is { } start && XmlConvert.ToTimeSpan(start.Value) != TimeSpan.Zero
            || period.Attribute("duration") is { } periodDuration
                && XmlConvert.ToTimeSpan(periodDuration.Value) != XmlConvert.ToTimeSpan(root.Attribute("mediaPresentationDuration")!.Value))
            throw Invalid();

        Rendition Read(bool video)
        {
            string? Field(XElement e, string key) => (string?)e.Attribute(key) ?? (string?)e.Parent?.Attribute(key);
            var rep = period.Elements(ns + "AdaptationSet").Elements(ns + "Representation").FirstOrDefault(r =>
                video ? Field(r,"codecs")?.StartsWith("avc1.") == true && Field(r,"height") == height.ToString()
                    && Field(r,"width") == width.ToString() : Field(r,"codecs") == "mp4a.40.2") ?? throw Invalid();
            var uri = source;
            foreach (var e in rep.AncestorsAndSelf().Reverse())
                if (e.Elements(ns + "BaseURL").SingleOrDefault() is { } location) uri = new Uri(uri, location.Value);
            var template = rep.Elements(ns + "SegmentTemplate").Concat(rep.Parent!.Elements(ns + "SegmentTemplate"))
                .SingleOrDefault() ?? throw Invalid();
            if (template.Elements().Any(e => e.Name != ns + "SegmentTimeline")
                || template.Elements().Count() > 1 || template.HasElements && template.Attribute("duration") != null)
                throw Invalid();
            if (template.Attribute("presentationTimeOffset") is { Value: not "0" }) throw Invalid();
            long scale = Number((string?)template.Attribute("timescale") ?? "1");
            long first = Number((string?)template.Attribute("startNumber") ?? "1");
            if (scale == 0) throw Invalid();
            var name = (string?)template.Attribute("media") ?? throw Invalid();
            var init = (string?)template.Attribute("initialization") ?? throw Invalid();
            var id = (string?)rep.Attribute("id") ?? throw Invalid();
            if (!Regex.IsMatch(id, @"^[a-zA-Z0-9_-]+$")) throw Invalid();
            List<Part> parts = [];
            long time = 0;
            Uri Expand(string pattern)
            {
                var path = Regex.Replace(pattern.Replace("$RepresentationID$", id), @"\$(Number|Time)(?:%0([1-9])d)?\$",
                    m => (m.Groups[1].Value == "Time" ? time : checked(first + parts.Count))
                        .ToString("D" + m.Groups[2].Value, CultureInfo.InvariantCulture));
                if (path.Contains('$') || path.Length == 0) throw Invalid();
                return new Uri(uri, path);
            }
            var header = new Part(Expand(init), 0);
            void Append(long d)
            {
                if (d <= 0 || parts.Count >= 10000) throw Invalid();
                parts.Add(new(Expand(name), d / (decimal)scale));
                time = checked(time + d);
            }
            if (template.Element(ns + "SegmentTimeline") is { } timeline)
            {
                foreach (var point in timeline.Elements())
                {
                    if (point.Name != ns + "S" || point.Attribute("t") is { } t && Number(t.Value) != time)
                        throw Invalid();
                    var repeat = Number((string?)point.Attribute("r") ?? "0");
                    var duration = Number((string?)point.Attribute("d"));
                    for (int i = 0; i <= repeat; i++) Append(duration);
                }
            }
            else
            {
                long duration = Number((string?)template.Attribute("duration"));
                var total = checked((long)Math.Ceiling(seconds * scale));
                while (time < total) Append(Math.Min(duration, total - time));
            }
            return new(first, header, parts);
        }
        return new(Read(true), Read(false), width, height);
    }
}
