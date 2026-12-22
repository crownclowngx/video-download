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
        md.AppendLine(Text(document.Title)).AppendLine();
        Details(group);
        foreach (var child in group.Children!) Write(child, 2);
        return md.ToString();

        void Write(ManifestNode node, int depth)
        {
            md.Append('#', Math.Min(6, depth)).Append(' ').AppendLine(Text(node.Title)).AppendLine();
            Details(node);
            if (node.Children != null)
                foreach (var child in node.Children) Write(child, depth + 1);
        }

        void Details(ManifestNode node)
        {
            if (node.DescriptionText != null)
                foreach (var line in node.DescriptionText.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    md.AppendLine(ManifestFormat.ValidUrl(line) ? Link("讲次页", line) : Text(line)).AppendLine();
            if (node.Url != null)
                md.AppendLine(Link(node.Type == "group" ? "主题主页" : "原版链接", node.Url)).AppendLine();
            if (node.MainlandUrl != null) md.AppendLine(Link("大陆链接", node.MainlandUrl)).AppendLine();
        }
    }

    private static string Text(string value) =>
        Regex.Replace(Regex.Replace(value.Trim(), @"\s+", " "), @"[\\#*_\[\]<>!|~\x60]", @"\$&");

    private static string Link(string label, string url) =>
        $"[{label}](<{url.Replace("<", "%3C").Replace(">", "%3E")}>)";
}
