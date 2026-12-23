using System.Text;
using VideoDownload.Infrastructure;
using VideoDownload.Manifests;

namespace VideoDownload.Providers.Bimsa;

// 清单的中文译述、课程大纲和讲义索引可能比官网播放页更完整，按确认的清单版本生成。
public sealed class BimsaOverview : IManifestOverview
{
    public bool IncludeForDescendants => true;

    public bool Applies(Manifest document, ManifestNode group) =>
        group.Type == "group" && (group.Url is { } url && BimsaSite.IsActivity(url) ||
            document.Id.StartsWith("bimsa-", StringComparison.OrdinalIgnoreCase) &&
            group.Id.StartsWith("course-", StringComparison.Ordinal));

    public string Render(Manifest document, ManifestNode group)
    {
        var md = new StringBuilder();
        md.AppendLine("# " + Text(group.Title)).AppendLine();
        Links(group, "课程原地址");
        md.AppendLine("- 来源清单：" + Text(document.Title));
        if (document.Revision is { Length: > 0 } revision) md.AppendLine("- 清单版本：" + Text(revision));
        md.AppendLine("- 课程编号：" + Text(group.Id));
        Details(group);
        foreach (var child in group.Children!) Write(child, 2);
        return md.ToString().ReplaceLineEndings("\n");

        void Write(ManifestNode node, int depth)
        {
            if (node.Type == "group")
            {
                md.AppendLine().Append('#', Math.Min(6, depth)).Append(' ').AppendLine(Text(node.Title)).AppendLine();
                Links(node, "原地址");
                Details(node);
                foreach (var child in node.Children!) Write(child, depth + 1);
                return;
            }
            md.Append("- ").Append(Text(node.Title));
            if (node.Type == "link") md.Append("（参考网页）");
            if (node.Date != null) md.Append(" · ").Append(Text(node.Date));
            if (node.Url != null) md.Append(" · ").Append(Link(node.Url));
            md.AppendLine();
            if (node.MainlandUrl != null) md.AppendLine("  - 大陆链接：" + Link(node.MainlandUrl));
            Details(node);
        }

        void Links(ManifestNode node, string label)
        {
            if (node.Url != null) md.AppendLine($"- {label}：{Link(node.Url)}");
            if (node.MainlandUrl != null) md.AppendLine("- 大陆链接：" + Link(node.MainlandUrl));
        }

        void Details(ManifestNode node)
        {
            if (node.Tags is { Count: > 0 }) md.AppendLine("- 标签：" + Text(string.Join(" · ", node.Tags)));
            if (node.DescriptionText is not { Length: > 0 } description) return;
            md.AppendLine();
            foreach (var line in description.ReplaceLineEndings("\n").Split('\n'))
            {
                if (line is "课程简介 / Abstract" or "先修要求 / Prerequisites" or "教学大纲 / Syllabus"
                    or "参考资料 / References" or "讲师介绍 / Biography")
                    md.AppendLine("## " + line).AppendLine();
                else
                    md.AppendLine(line.Length == 0 ? "" : Text(line) + "  ");
            }
        }
    }

    private static string Text(string value) =>
        value.Replace("<", "&lt;").Replace(">", "&gt;").ReplaceLineEndings(" ");

    private static string Link(string url) => "<" + url.Replace("<", "%3C").Replace(">", "%3E") + ">";
}
