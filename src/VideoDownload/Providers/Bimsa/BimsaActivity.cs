using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace VideoDownload.Providers.Bimsa;

internal sealed record ActivitySlot(bool Video, BimsaItem? Item, string Date, string Title, string? Reason = null)
{
    internal string Label => string.Join(" ", new[] { Date, Item?.Id, Title }.Where(x => !string.IsNullOrEmpty(x)));
}

internal sealed class BimsaActivity(string folder, string id, string title, string markdown, List<ActivitySlot> slots)
{
    internal const string Prefix = "v1:overview:";
    internal string Markdown => markdown;
    // 同一课程更新后，旧版综合资料不能让预检跳过新版本。任务只保存定位信息和内容摘要。
    internal string Key { get; } = $"{Prefix}{folder}:{id}:" +
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(markdown)));

    internal static string Source(string folder) => $"https://bimsa.net/activity/{Uri.EscapeDataString(folder)}/";

    internal static bool ValidFolder(string folder) =>
        Regex.IsMatch(folder, @"\A[\p{L}\p{N}∞][\p{L}\p{N}∞_.()–\x60-]{0,159}\z");

    internal static string? Folder(Uri uri)
    {
        if (uri.Query != "") return null;
        var match = Regex.Match(uri.AbsolutePath, @"^/activity/([^/]+)/?$");
        var folder = Uri.UnescapeDataString(match.Groups[1].Value);
        return ValidFolder(folder) ? folder : null;
    }

    internal static string RestoreFolder(string key)
    {
        if (key.Split(':') is ["v1", "overview", var folder, var id, var hash] && ValidFolder(folder)
            && Regex.IsMatch(id, @"\A[0-9]+\z") && Regex.IsMatch(hash, @"\A[a-f0-9]{64}\z"))
            return folder;
        throw new InvalidDataException("BIMSA 活动标识无效。");
    }

    internal bool Contains(BimsaItem item) => slots.Any(slot => slot.Item == item);

    internal Node Overview(string site) => new("overview", "综合")
    {
        File = new(site, Key, "综合", "md", "", "", "overview") { Previewable = true }
    };

    internal Catalog Catalog(string site)
    {
        var root = new Node("activity:" + id, title) { Folder = "activity" };
        var overview = Overview(site);
        root.Children.Add(overview);
        List<Scope> scopes = [new("全部", root.Id), new("综合", overview.Id)];
        List<FolderRule> folders = [new("activity", "按活动建目录")];
        AddGroup(true, "videos", "视频");
        AddGroup(false, "notes", "课件");
        return new(site, title, Source(folder), null, root, root.Id, [root.Id], [.. scopes], [.. folders]);

        void AddGroup(bool video, string key, string name)
        {
            var group = new Node(key, name) { Folder = key };
            foreach (var slot in slots.Where(x => x.Video == video))
            {
                // 纯排期仅展示。无 File、无加载器的叶节点在选择器中禁用，不参与计数、预检或队列。
                var location = slot.Item?.Key ?? $"{key}:empty:{group.Children.Count}";
                group.Children.Add(new(location, slot.Label) { File = slot.Item?.Resource(site), Note = slot.Reason });
            }
            if (group.Children.Count == 0) return;
            root.Children.Add(group);
            if (group.Children.All(x => x.File == null)) return;
            scopes.Add(new(name, key));
            folders.Add(new(key, name + "子目录"));
        }
    }

    // 读取赋值后的一个完整 JSON 值。数组可能跨行，正文也可能包含括号、分号和转义引号。
    private static JsonNode? Embedded(string html, string pattern)
    {
        var mark = Regex.Match(html, pattern, RegexOptions.Multiline | RegexOptions.CultureInvariant);
        if (!mark.Success) return null;
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(html[(mark.Index + mark.Length)..]));
        return JsonNode.Parse(ref reader);
    }

    internal static BimsaActivity Parse(string folder, string html)
    {
        try
        {
            return ParseActivity(folder, html);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            throw new InvalidDataException("BIMSA 活动页的数据格式已变化，无法安全提取清单。");
        }
    }

    private static BimsaActivity ParseActivity(string folder, string html)
    {
        const string assignment = @"^[ \t]*(?:(?:let|const|var)\s+)?";
        var details = Embedded(html, assignment + @"detailJSON\s*=\s*");
        bool program = details == null;
        details ??= Embedded(html, assignment + @"details\s*=\s*");
        var detail = details is JsonArray { Count: 1 } list ? list[0] as JsonObject : details as JsonObject;
        if (detail == null || Uri.UnescapeDataString(detail.Text("Folder")) != folder
            || !Regex.IsMatch(detail.Text("ID"), @"^[0-9]+$") || detail.Text("Title") == "")
            throw new InvalidDataException("无法核对 BIMSA 活动编号、目录和标题，请检查活动页。");

        var title = BimsaMarkdown.Line(detail.Text("Title"));
        var slots = new List<ActivitySlot>();
        var seen = new HashSet<string>();
        JsonObject[] talks = [];
        if (details is JsonObject)
        {
            foreach (var video in new[] { true, false })
            {
                var field = video ? "videos" : "notes";
                var rows = Embedded(html, @"\bdata\s*:\s*\{\s*" + field + @"\s*:\s*");
                if (rows is not JsonArray entries)
                    throw new InvalidDataException("BIMSA 课程的资源清单缺失，请检查页面结构。");
                if (detail.Text(video ? "Video Public" : "Notes Public") != "1") continue;
                foreach (var entry in entries)
                {
                    if (entry is not JsonObject row || !row.ContainsKey("ID"))
                        throw new InvalidDataException("BIMSA 课程资源缺少文件标识字段。");
                    Add(row.Text("ID"), video, row.Text("Date"), "");
                }
            }
        }
        else
        {
            var rows = Embedded(html, assignment + (program ? "talks" : "talkJSON") + @"\s*=\s*");
            if (rows is not JsonArray entries)
                throw new InvalidDataException("BIMSA 活动报告列表缺失。");
            talks = entries.Select(x => x?.AsObject() ?? throw new InvalidDataException("报告信息缺失。"))
                .OrderBy(x => x.Text("Date"), StringComparer.Ordinal).ThenBy(x => x.Text("Start Time"), StringComparer.Ordinal)
                .ToArray();
            foreach (var talk in talks)
            {
                var label = BimsaMarkdown.Line(talk.Text("Title"));
                foreach (var video in new[] { true, false })
                {
                    var field = video ? "Video" : "Notes";
                    var flag = field + " Public";
                    // 会议模板逐场检查公开状态，研讨班模板通常只声明整场活动的公开状态。
                    if (detail.Text(flag) is "0" or "2" || (program || talk.ContainsKey(flag)
                        ? talk.Text(flag) != "1" : detail.Text(flag) != "1")) continue;
                    if (talk.Text(field) != "" || video && (label != "" || talk.Text("Speaker") != ""))
                        Add(talk.Text(field), video, talk.Text("Date"), label);
                }
            }
        }

        var md = BimsaMarkdown.Render(detail, Source(folder), talks, slots);
        return new(folder, detail.Text("ID"), title, md, slots);

        void Add(string name, bool video, string date, string label)
        {
            date = BimsaMarkdown.Line(date);
            if (name == "")
            {
                if (date != "") slots.Add(new(video, null, date, label, video ? "仅排期，暂无视频" : "暂无课件"));
                return;
            }
            var item = BimsaItem.FromFile(name, video);
            if (item == null)
            {
                var extension = Regex.Match(name, @"\.([a-zA-Z0-9]{1,8})$").Groups[1].Value;
                slots.Add(new(video, null, date, label, $"暂不支持 {extension}".Trim()));
                return;
            }
            if (seen.Add(item.Key)) slots.Add(new(video, item, date, label));
        }
    }
}
