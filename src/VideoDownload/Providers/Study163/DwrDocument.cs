using System.Text.RegularExpressions;

namespace VideoDownload.Providers.Study163;

/// <summary>只读取对象字段和数组引用。字符串作为一个整体处理，不解释返回的脚本。</summary>
internal sealed class DwrDocument
{
    private readonly Dictionary<string, Dictionary<string, string>> objects = [];
    private readonly Dictionary<string, SortedDictionary<int, string>> arrays = [];
    private static readonly Regex Assign = new(
        """\b(s\d+)(?:\.(\w+)|\[(\d+)\])\s*=\s*("(?:\\.|[^"\\])*"|[^;"]*);""",
        RegexOptions.NonBacktracking);
    public string? CourseId { get; }
    public IEnumerable<Dictionary<string, string>> Records => objects.Values;

    public DwrDocument(string raw)
    {
        if (raw.Contains("_remoteHandleException") || !raw.Contains("_remoteHandleCallback"))
            throw new InvalidDataException("云课堂未返回有效的课程数据。");
        var callback = raw[raw.LastIndexOf("_remoteHandleCallback", StringComparison.Ordinal)..];
        CourseId = Regex.Match(callback, @"\bcourseDto\s*:\s*(s\d+)\b").Groups[1].Value;
        foreach (Match declaration in Regex.Matches(raw, @"\bvar\s+(s\d+)\s*=\s*\[\]"))
            arrays[declaration.Groups[1].Value] = [];
        foreach (Match match in Assign.Matches(raw))
        {
            var id = match.Groups[1].Value;
            var field = match.Groups[2].Value;
            var value = match.Groups[4].Value;
            if (field.Length == 0)
            {
                if (!arrays.TryGetValue(id, out var list))
                    arrays[id] = list = [];
                list.Add(int.Parse(match.Groups[3].Value), value);
                continue;
            }
            if (!objects.TryGetValue(id, out var fields))
                objects[id] = fields = [];
            fields[field] = value.StartsWith('"') ? Regex.Unescape(value[1..^1]) : value;
        }
    }

    public Dictionary<string, string> Object(string? id) =>
        id != null && objects.TryGetValue(id, out var fields) ? fields :
            throw new InvalidDataException("云课堂目录缺少引用对象。");

    public IEnumerable<Dictionary<string, string>> Children(string? id)
    {
        if (id == null || !arrays.TryGetValue(id, out var items))
            throw new InvalidDataException("云课堂目录未完整返回章节或课时。");
        int index = 0;
        foreach (var item in items)
        {
            if (item.Key != index++)
                throw new InvalidDataException("云课堂课时顺序不完整。");
            yield return Object(item.Value);
        }
    }
}
