using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Text.Unicode;

namespace VideoDownload.Manifests;

public abstract class Description
{
    public required string Id { get; init; }
    public required string Title { get; set; }
    [JsonPropertyName("description")] public string? DescriptionText { get; set; }
    public List<string>? Tags { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    public bool Matches(string query) =>
        new[] { Title, DescriptionText }.Concat(Tags ?? []).Any(x =>
            x?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
}

public sealed class Manifest : Description
{
    public required int SchemaVersion { get; init; }
    public string? Author { get; set; }
    public string? Revision { get; set; }
    public required List<ManifestNode> Items { get; init; }

    public static Manifest Create() => new()
    {
        SchemaVersion = 1, Id = Guid.NewGuid().ToString("N"), Title = "未命名清单", Items = []
    };

    public IEnumerable<Position> Outline() => Traverse(Items, null, 1, "");

    private static IEnumerable<Position> Traverse(List<ManifestNode> list, ManifestNode? parent,
        int depth, string prefix)
    {
        foreach (var node in list)
        {
            // 路径只用于定位。超长章节名不能随整个子树重复分配。
            var trail = prefix + (node.Title.Length > 120 ? node.Title[..120] + "…" : node.Title);
            yield return new(node, parent, list, depth, trail);
            if (node.Children != null)
                foreach (var child in Traverse(node.Children, node, depth + 1, trail + " / "))
                    yield return child;
        }
    }

    [JsonIgnore] public bool CanEdit => Extra is not { Count: > 0 } &&
        Outline().All(p => p.Node.Known && p.Node.Extra is not { Count: > 0 });
}

public sealed record Position(ManifestNode Node, ManifestNode? Parent, List<ManifestNode> Siblings,
    int Depth, string Trail);

public sealed class ManifestNode : Description
{
    public required string Type { get; set; }
    public List<ManifestNode>? Children { get; init; }
    public string? Url { get; set; }
    public string? MainlandUrl { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool BilibiliPublished { get; set; }
    public string? Date { get; set; }
    [JsonIgnore] public bool Known => Type is "group" or "link" or "scheduled" or "source";
    [JsonIgnore] public bool SupportsLinks => Type is "group" or "source" or "link";
    [JsonIgnore] public bool HasAlternative => SupportsLinks && !string.IsNullOrWhiteSpace(MainlandUrl);
    [JsonIgnore] public string UrlLabel => Type == "link" ? "网页链接" : "原版链接";
    public string? Address(bool mainland) => SupportsLinks
        ? HasAlternative && (mainland || Type == "group" && Url == null) ? MainlandUrl : Url
        : null;
}

public record Problem(string? NodeId, string Field, string Message);

/// <summary>外部清单和编辑器共用同一读写规则。草稿只检查结构，允许字段尚未完成。</summary>
public static class ManifestFormat
{
    public const int MaxBytes = 8 * 1024 * 1024, MaxDepth = 16, MaxNodes = 25000;

    public static void CheckSize(long bytes)
    {
        if (bytes > MaxBytes) throw new InvalidDataException($"清单超过 {MaxBytes / (1024 * 1024)} MiB。");
    }

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        MaxDepth = 48
    };
    private static readonly JsonSerializerOptions Pretty = new(Json) { WriteIndented = true };

    public static Manifest Parse(ReadOnlySpan<byte> bytes)
    {
        CheckSize(bytes.Length);
        if (bytes.StartsWith(new byte[] { 239, 187, 191 })) bytes = bytes[3..];
        var document = JsonSerializer.Deserialize<Manifest>(bytes, Json)
            ?? throw new InvalidDataException("缺少清单根对象。");
        CheckStructure(document);
        if (Issues(document).FirstOrDefault() is { } problem)
        {
            var index = document.Outline().TakeWhile(p => p.Node.Id != problem.NodeId).Count();
            var location = problem.NodeId == null ? "清单" : $"第 {index + 1} 个条目";
            throw new InvalidDataException($"{location}的{problem.Field}无效。{problem.Message}");
        }
        return document;
    }

    internal static void CheckStructure(Manifest doc)
    {
        if (doc.SchemaVersion != 1) throw new InvalidDataException("仅支持清单版本 1。");
        if (doc.Items == null || string.IsNullOrWhiteSpace(doc.Id) || doc.Title == null)
            throw new InvalidDataException("清单根对象缺少有效的编号、标题或条目数组。");

        HashSet<string> ids = [];
        void Check(List<ManifestNode> nodes, int depth)
        {
            foreach (var n in nodes)
            {
                if (depth > MaxDepth || ids.Count >= MaxNodes)
                    throw new InvalidDataException($"最多支持 {MaxDepth} 层、{MaxNodes} 个条目。");
                if (n == null || string.IsNullOrWhiteSpace(n.Id) || string.IsNullOrWhiteSpace(n.Type) || n.Title == null)
                    throw new InvalidDataException("条目缺少编号、类型或标题。");
                if (!ids.Add(n.Id)) throw new InvalidDataException("存在重复的条目 ID。");
                if (n.Known && ((n.Type == "group") != (n.Children != null) ||
                    !n.SupportsLinks && (n.Url != null || n.MainlandUrl != null) ||
                    n.Type != "group" && n.BilibiliPublished ||
                    n.Type != "scheduled" && n.Date != null))
                    throw new InvalidDataException("条目类型与字段不匹配。");
                if (n.Children != null) Check(n.Children, depth + 1);
            }
        }
        Check(doc.Items, 1);
    }

    public static IEnumerable<Problem> Issues(Manifest doc)
    {
        foreach (var item in doc.Outline().Select(p => (Description)p.Node).Prepend(doc))
        {
            var node = item as ManifestNode;
            var id = node?.Id;
            if (string.IsNullOrWhiteSpace(item.Title))
                yield return new(id, "标题", "请填写标题。");
            if (item.Tags?.Any(string.IsNullOrWhiteSpace) == true)
                yield return new(id, "标签", "标签不能为空。");
            foreach (var (field, value) in new[] { ("标题", item.Title), ("导读与说明", item.DescriptionText),
                ("编号", item.Id), ("作者", node == null ? doc.Author : null),
                ("内容版本", node == null ? doc.Revision : null) })
                if (Private(value)) yield return new(id, field, "请移除本机路径、凭据或临时地址。");
            if (item.Tags?.Any(Private) == true)
                yield return new(id, "标签", "请移除本机路径、凭据或临时地址。");
            if (node == null) continue;
            if (node.SupportsLinks && (node.Type != "group" || node.Url != null) && !ValidUrl(node.Url))
                yield return new(id, node.UrlLabel, "请填写有效的公开网页链接。");
            if (node.HasAlternative && !ValidUrl(node.MainlandUrl))
                yield return new(id, "大陆链接", "大陆链接格式无效或含敏感参数。");
            if (node.Type == "scheduled" && !DateOnly.TryParseExact(node.Date, "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
                yield return new(id, "日期", "请按 YYYY-MM-DD 填写排期日期。");
        }
    }

    private static bool Private(string? value) => value != null && Regex.IsMatch(Uri.UnescapeDataString(value),
        @"[a-z]:[\\/](?!/)|\\\\|file:/{1,3}|(?:^|\s)/(?:users|home|tmp|var|etc|mnt)/|(?:authorization|cookie|password|access_token|token|signature|sessionid|api_key|x-amz-signature|x-goog-signature|sig|auth|secret|expires)\s*[:=]|bearer\s+\S+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool ValidUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" &&
        u.UserInfo.Length == 0 && !u.IsLoopback && u.HostNameType == UriHostNameType.Dns &&
        u.Host.Contains('.') && !value.Any(char.IsWhiteSpace) && !value.Contains('\\') &&
        !Private(value) && !u.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) &&
        !u.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase);

    // 本地清单常在 Git 中维护。沿用原节点的字段顺序、换行和缩进，避免改一项重排整份文件。
    internal static byte[] Rewrite(Manifest doc, byte[] original)
    {
        ValidateExport(doc);
        var bom = original.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
        using var source = JsonDocument.Parse(original.AsMemory(bom));
        var old = new Dictionary<string, JsonElement>();
        void Index(JsonElement node, string key)
        {
            if (!node.TryGetProperty(key, out var children)) return;
            foreach (var child in children.EnumerateArray())
            {
                old[child.GetProperty("id").GetString()!] = child;
                Index(child, "children");
            }
        }
        Index(source.RootElement, "items");
        var newline = original.AsSpan().IndexOf("\r\n"u8) >= 0 ? "\r\n" : "\n";
        var firstLine = Array.IndexOf(original, (byte)'\n');
        var indent = original.AsSpan(firstLine + 1);
        var tabs = indent.StartsWith("\t"u8);
        var width = indent.IndexOfAnyExcept(tabs ? (byte)'\t' : (byte)' ');
        using var output = new MemoryStream(original.Length);
        output.Write(original, 0, bom);
        using var writer = new Utf8JsonWriter(output, new()
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, NewLine = newline, Indented = firstLine >= 0,
            IndentCharacter = tabs ? '\t' : ' ', IndentSize = width is > 0 and <= 127 ? width : 2
        });

        void Write(JsonElement node, JsonElement previous, string list)
        {
            writer.WriteStartObject();
            void Property(string name, JsonElement value)
            {
                writer.WritePropertyName(name);
                if (name != list)
                {
                    if (previous.ValueKind == JsonValueKind.Object && previous.TryGetProperty(name, out var saved) &&
                        JsonElement.DeepEquals(saved, value))
                        writer.WriteRawValue(saved.GetRawText(), skipInputValidation: true);
                    else value.WriteTo(writer);
                    return;
                }
                writer.WriteStartArray();
                foreach (var child in value.EnumerateArray())
                    Write(child, old.GetValueOrDefault(child.GetProperty("id").GetString()!), "children");
                writer.WriteEndArray();
            }
            if (previous.ValueKind == JsonValueKind.Object)
                foreach (var field in previous.EnumerateObject())
                    if (node.TryGetProperty(field.Name, out var value)) Property(field.Name, value);
            foreach (var field in node.EnumerateObject())
                if (previous.ValueKind != JsonValueKind.Object || !previous.TryGetProperty(field.Name, out _))
                    Property(field.Name, field.Value);
            writer.WriteEndObject();
        }
        Write(JsonSerializer.SerializeToElement(doc, Json), source.RootElement, "items");
        writer.Flush();
        if (original[^1] == '\n') output.Write(Encoding.UTF8.GetBytes(newline));
        CheckSize(output.Length);
        return output.ToArray();
    }

    private static void ValidateExport(Manifest doc)
    {
        CheckStructure(doc);
        if (!doc.CanEdit) throw new InvalidDataException("含未知节点或扩展字段，仅可阅读。");
        if (Issues(doc).FirstOrDefault() is { } problem) throw new InvalidDataException(problem.Message);
    }

    public static byte[] Export(Manifest doc)
    {
        ValidateExport(doc);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(doc, Pretty);
        CheckSize(bytes.Length);
        return bytes;
    }
}
