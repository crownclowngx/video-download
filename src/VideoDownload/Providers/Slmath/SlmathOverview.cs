using System.Text;
using System.Text.RegularExpressions;
using VideoDownload.Infrastructure;
using VideoDownload.Manifests;

namespace VideoDownload.Providers.Slmath;

public sealed class SlmathOverview : IManifestOverview
{
    public bool Applies(Manifest document, ManifestNode group) =>
        document.Id.StartsWith("slmath-", StringComparison.OrdinalIgnoreCase) &&
        group.Id.StartsWith("topic-", StringComparison.Ordinal) && group.Type == "group";

    public string Render(Manifest document, ManifestNode group)
    {
        var md = new StringBuilder();
        md.Append("# ").AppendLine(Text(group.Title)).AppendLine();
        var parent = document.Outline().FirstOrDefault(p => p.Node == group)?.Parent;
        md.AppendLine(Text(document.Title + (parent == null ? "" : " · " + parent.Title))).AppendLine();
        if (document.Revision != null) md.Append("清单版本 / Revision · ").AppendLine(Text(document.Revision)).AppendLine();
        Details(group);
        foreach (var child in group.Children!) Write(child, 2);
        if (document.DescriptionText != null)
        {
            md.AppendLine("## 关于本清单 / About this collection").AppendLine();
            Description(document);
        }
        return md.ToString();

        void Write(ManifestNode node, int depth)
        {
            md.Append('#', Math.Min(6, depth)).Append(' ').AppendLine(Text(node.Title)).AppendLine();
            Details(node);
            if (node.Children != null)
                foreach (var child in node.Children) Write(child, depth + 1);
        }

        void Description(Description node)
        {
            if (node.DescriptionText != null)
                foreach (var line in node.DescriptionText.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    md.AppendLine(ManifestFormat.ValidUrl(line)
                        ? Link(line.Contains("/schedules/") ? "讲次页 / Session" : "参考网页 / Reference", line)
                        : Text(line)).AppendLine();
            if (node.Tags is { Count: > 0 })
                md.Append("**关键词 / Keywords** · ").AppendLine(Text(string.Join(" · ", node.Tags))).AppendLine();
        }

        void Details(ManifestNode node)
        {
            Description(node);
            if (node.Url != null)
                md.AppendLine(Link(node.Type == "group" ? "主题主页 / Overview" : "原版链接 / Original", node.Url)).AppendLine();
            if (node.MainlandUrl != null) md.AppendLine(Link("大陆链接 / Mainland", node.MainlandUrl)).AppendLine();
        }
    }

    private static string Text(string value) =>
        Regex.Replace(Regex.Replace(value.Trim(), @"\s+", " "), @"[\\#*_\[\]<>!|~\x60]", @"\$&");

    private static string Link(string label, string url) =>
        $"[{label}](<{url.Replace("<", "%3C").Replace(">", "%3E")}>)";
}
