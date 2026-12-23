using System.Text;
using VideoDownload.Infrastructure;
using VideoDownload.Manifests;

namespace VideoDownload.Providers.YouTube;

// 只使用用户确认的清单版本，单讲下载也附上该课的完整索引。
public sealed class YouTubeOverview : IManifestOverview
{
    public bool IncludeForDescendants => true;
    public bool Applies(Manifest document, ManifestNode group) =>
        group.Type == "group" && group.Url is { } url && YouTubeSite.IsPlaylist(url);

    public string Render(Manifest document, ManifestNode group)
    {
        var md = new StringBuilder();
        md.Append("# ").AppendLine(Text(group.Title)).AppendLine();
        md.Append("- 来源清单：").AppendLine(Text(document.Title));
        if (document.Author is { Length: > 0 } author) md.Append("- 编制方：").AppendLine(Text(author));
        if (document.Revision is { Length: > 0 } revision) md.Append("- 清单版本：").AppendLine(Text(revision));
        md.Append("- 所在章节：").AppendLine(Text(document.Outline().First(p => p.Node == group).Trail));
        md.Append("- 播放列表：").AppendLine(Link(group.Url!));
        Details(group);
        md.AppendLine().AppendLine("## 课程目录");
        foreach (var child in group.Children!) Write(child, 3);
        return md.ToString().ReplaceLineEndings("\n");

        void Write(ManifestNode node, int depth)
        {
            md.AppendLine().Append('#', Math.Min(depth, 6)).Append(' ').AppendLine(Text(node.Title)).AppendLine();
            if (node.Date is { Length: > 0 } date) md.AppendLine(Text(date));
            if (node.Url != null) md.AppendLine(Link(node.Url));
            if (node.MainlandUrl != null) md.Append("- 大陆链接：").AppendLine(Link(node.MainlandUrl));
            Details(node);
            if (node.Children != null)
                foreach (var child in node.Children) Write(child, depth + 1);
        }

        void Details(ManifestNode node)
        {
            if (node.DescriptionText is not { Length: > 0 } description) return;
            md.AppendLine();
            foreach (var line in description.ReplaceLineEndings("\n").Split('\n'))
                md.AppendLine(Text(line));
        }
    }

    private static string Text(string value) => value.ReplaceLineEndings(" ")
        .Replace("<", "&lt;").Replace(">", "&gt;").Replace("[", "\\[");
    private static string Link(string url) => "<" + url.Replace("<", "%3C").Replace(">", "%3E") + ">";
}
