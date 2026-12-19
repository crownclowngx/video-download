using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace VideoDownload.Providers.Bimsa;

internal static class BimsaMarkdown
{
    internal static string Text(this JsonObject obj, string field) => obj[field]?.ToString().Trim() ?? "";

    private static IEnumerable<JsonObject> Rows(JsonObject obj, string field)
    {
        if (obj[field] == null || obj.Text(field) == "") return [];
        var array = obj[field] as JsonArray ?? JsonNode.Parse(obj.Text(field)) as JsonArray;
        return array?.OfType<JsonObject>() ?? [];
    }

    private static string Link(string label, string address)
    {
        if (address == "" || !Uri.TryCreate(new Uri("https://bimsa.net/"), WebUtility.HtmlDecode(address), out var url)
            || url.Scheme is not ("http" or "https") || url.UserInfo != ""
            || Regex.IsMatch(url.Query, @"(?i)[?&](?:pwd|password|token|key|sign|signature|auth)="))
            return label;
        return $"[{label}](<{url.AbsoluteUri}>)";
    }

    // 仅转换正文中的展示标记，保留公式、段落及参考资料链接，不嵌入可执行 HTML。
    private static string Body(string raw)
    {
        const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        var text = Regex.Replace(raw, @"(?s)<(script|style)\b[^>]*>.*?</\1\s*>", "", flags);
        text = Regex.Replace(text, @"<a\b[^>]*?\bhref\s*=\s*['""]([^'""]*)['""][^>]*>([^<]*)</a\s*>",
            m => Link(m.Groups[2].Value, m.Groups[1].Value), flags);
        text = Regex.Replace(text, @"<li\b[^>]*>", "\n- ", flags);
        text = Regex.Replace(text, @"<(?:br\b[^>]*|/(?:p|div|li|tr|h[1-6]))\s*>", "\n", flags);
        text = Regex.Replace(text, @"</?[a-z][a-z0-9]*(?:\s+[^>]*)?/?>", "", flags);
        text = WebUtility.HtmlDecode(text).Replace('\u00a0', ' ').ReplaceLineEndings("\n");
        return string.Join("\n\n", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    internal static string Line(string raw) => Body(raw).Replace("\n\n", " ");

    private static string Join(params string[] parts) => string.Join(" · ", parts.Where(x => x.Length != 0));
    private static string Range(JsonObject obj, string unit) =>
        string.Join(" – ", new[] { obj.Text("Start " + unit), obj.Text("End " + unit) }.Where(x => x != "").Distinct());

    internal static string Render(JsonObject detail, string source, JsonObject[] talks,
        List<ActivitySlot> slots)
    {
        var md = new StringBuilder();
        void Section(string title, string body)
        {
            if (body.Length > 0) md.AppendLine().AppendLine("## " + title).AppendLine().AppendLine(body);
        }
        void Fact(string title, string value)
        {
            if (value.Length > 0) md.AppendLine($"- **{title}**　{value}");
        }
        md.AppendLine("# " + Line(detail.Text("Title"))).AppendLine();
        Fact("中文标题", Line(detail.Text("CTitle")));
        Fact("来源", Link("BIMSA 活动页", source));
        Fact("类型", detail.Text("Category"));
        Fact("日期", Range(detail, "Date"));
        foreach (var row in Rows(detail, "Schedule"))
            Fact("时间与地点", Join(row.Text("Section"), row.Text("Weekday"), Range(row, "Time"), row.Text("Venue")));
        foreach (var key in new[] { "Organizer", "TA" })
        {
            foreach (var person in Rows(detail, key))
            {
                if (key == "TA" && person.Text("Display") != "1") continue;
                var name = Join(person.Text("Name"), person.Text("CName"));
                var role = key == "TA" ? "助教" : detail.Text("Category") == "Course" ? "讲师" : "组织者";
                var web = person.Text("Web");
                if (web == "" && person.Text("Folder") != "")
                    web = "/people/" + Uri.EscapeDataString(person.Text("Folder"));
                Fact(role, Join(Link(name, web), person.Text("Title"), person.Text("Affiliation")));
            }
        }
        Fact("授课语言", detail.Text("Language"));
        Fact("适合人群", Line(detail.Text("Audience")));
        Fact("课时", detail.Text("Hours"));
        Fact("计划课时", detail.Text("Expect Hours"));
        Fact("授课方式", detail.Text("Equipment"));
        Fact("报名截止", detail.Text("Deadline"));
        Fact("费用", detail.Text("Fee"));
        if (detail.Text("Link") != "") Fact("活动链接", Link("活动网站", detail.Text("Link")));
        if (detail.Text("Poster") is { Length: > 0 } poster)
            Fact("海报", Link("查看海报", "/img/code/" + Uri.EscapeDataString(poster)));
        foreach (var key in new[] { "Video Public", "Notes Public" })
            Fact(key == "Video Public" ? "视频公开" : "课件公开",
                detail.Text(key) switch { "1" => "是", "0" or "2" => "否", _ => "" });

        foreach (var (field, heading) in new[] {
            ("Prerequisite", "先修要求"), ("Abstract", "简介"), ("Syllabus", "教学大纲"),
            ("Reference", "参考资料"), ("Speaker Intro", "讲者介绍") })
        {
            var body = Body(detail.Text(field));
            var chinese = Body(detail.Text("C" + field));
            Section(heading, string.Join("\n\n", new[] { body, chinese }.Where(x => x != "").Distinct()));
        }
        if (detail.Text("Module").Contains("More")) Section("补充信息", Body(detail.Text("More")));

        if (talks.Length > 0)
        {
            md.AppendLine().AppendLine("## 报告日程");
            foreach (var talk in talks)
            {
                var title = Line(talk.Text("Title"));
                if (title == "") title = talk.Text("Type");
                if (title == "") title = "报告";
                if (Regex.IsMatch(talk.Text("ID"), @"^[0-9]+$")) title = Link(title, "/talk.html?id=" + talk.Text("ID"));
                md.AppendLine().AppendLine("### " + Join(talk.Text("Date"), title)).AppendLine();
                Fact("时间与地点", Join(Range(talk, "Time"), talk.Text("Venue")));
                Fact("报告人", Join(talk.Text("Speaker"), talk.Text("CName"), talk.Text("Affiliation")));
                foreach (var text in new[] { talk.Text("Abstract"), talk.Text("CAbstract") }.Distinct())
                    if (text != "") md.AppendLine().AppendLine(Body(text));
            }
        }
        foreach (var video in new[] { true, false })
        {
            var group = slots.Where(x => x.Video == video).ToList();
            md.AppendLine().AppendLine($"## {(video ? "视频" : "课件")}（{group.Count(x => x.Item != null)}）").AppendLine();
            if (group.Count == 0) md.AppendLine("暂无可下载的公开文件。");
            foreach (var slot in group)
                md.AppendLine("- " + Join(slot.Date, slot.Title, slot.Item is { } item
                    ? Link(item.FileName, item.Source) : slot.Reason!));
        }
        return md.ToString().ReplaceLineEndings("\n");
    }
}
