using System.Text.RegularExpressions;

namespace VideoDownload.Infrastructure.Network;

/// <summary>仅做本地候选筛选。不能替代实际连接、DNS 和跳转检查。</summary>
public static class WebInputs
{
    private static readonly Regex Links = new(@"https?://[^\s<>""'，。！？、；：（）【】《》]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static IEnumerable<(int Offset, string Input)> Candidates(string text)
    {
        foreach (Match match in Links.Matches(text))
        {
            var value = match.Value.TrimEnd('.', ',', ';', '!', ')', ']', '”', '’');
            if (value.Length > 4096 || value.Contains('\\') || value.Any(char.IsControl)
                || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsDefaultPort
                || uri.UserInfo.Length > 0 || uri.IsLoopback || uri.HostNameType != UriHostNameType.Dns)
                continue;
            var host = uri.IdnHost.TrimEnd('.');
            if (host.Contains('.') && !host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
                && !host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
                yield return (match.Index, value);
        }
    }
}
