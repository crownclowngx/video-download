using System.Net;
using System.Text.RegularExpressions;
using VideoDownload.Infrastructure.Network;

namespace VideoDownload.Providers.Xiaohongshu;

public sealed class XiaohongshuLinks(ITransferBudget budget, HttpMessageHandler? handler = null) : IDisposable
{
    private readonly HttpClient http = new(handler ?? new PublicMediaHandler()) { Timeout = TimeSpan.FromSeconds(15) };
    private readonly Dictionary<string, (Uri Page, long Created)> recent = new();
    internal static string Canonical(string id) => "https://www.xiaohongshu.com/explore/" + id;
    internal static bool ValidId(string id) => Regex.IsMatch(id, @"\A[0-9a-f]{24}\z");
    public void Dispose() { Clear(); http.Dispose(); }

    // 短链和分享参数只参与本次访问，永远不成为 Catalog.Source 或资源键。
    private static Uri? Parse(string text)
    {
        if (text.Length > 4096 || text.Contains('\\') || text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            || !Uri.TryCreate(text, UriKind.Absolute, out var link) || link.Scheme is not ("http" or "https")
            || !link.IsDefaultPort || link.UserInfo != "") return null;
        var path = link.AbsolutePath.TrimEnd('/');
        if (link.IdnHost is "xhslink.com" or "www.xhslink.com")
            return Regex.IsMatch(path, @"\A/(?:[a-zA-Z]/)?[a-zA-Z0-9_-]{4,96}\z")
                ? new Uri("https://" + link.IdnHost + path + link.Query) : null;
        if (link.IdnHost is not ("xiaohongshu.com" or "www.xiaohongshu.com")
            || !Regex.IsMatch(path, @"\A/(?:explore|discovery/item)/[0-9a-f]{24}\z")) return null;
        var query = link.Query.TrimStart('?').Split('&').Where(x =>
            x.StartsWith("xsec_token=", StringComparison.Ordinal) || x.StartsWith("xsec_source=", StringComparison.Ordinal));
        var context = string.Join('&', query);
        return new Uri("https://www.xiaohongshu.com" + path + (context == "" ? "" : "?" + context));
    }

    internal static bool Matches(string input) => Parse(input) != null;

    internal async Task<(string Id, Uri Page)> Expand(string input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var page = Parse(input) ?? throw new InvalidDataException("请提供小红书视频笔记链接。");
        for (int i = 0; page.IdnHost != "www.xiaohongshu.com"; i++)
        {
            if (i >= 3) throw new InvalidDataException("小红书短链跳转过多，请重新分享笔记。");
            using var slot = await budget.Acquire(page.IdnHost, ct, TransferPurpose.Metadata);
            using var request = new HttpRequestMessage(HttpMethod.Get, page);
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new SitePauseRequired("小红书限制了请求频率，请稍后再试。");
            if (response.StatusCode is not (HttpStatusCode.Redirect or HttpStatusCode.MovedPermanently
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect or HttpStatusCode.SeeOther)
                || response.Headers.Location is not { } location || !Uri.TryCreate(page, location, out var target)
                || target.Scheme != "https" || Parse(target.AbsoluteUri) is not { } next)
                throw new InvalidDataException("短链失效或未跳转到小红书笔记，请重新分享。");
            page = next;
        }
        var id = page.Segments[^1];
        return (id, page.Query == "" ? Lookup(id, page) : page);
    }

    internal Uri Lookup(string id, Uri? fallback = null)
    {
        lock (recent)
        {
            if (recent.TryGetValue(id, out var value) && Stopwatch.GetElapsedTime(value.Created) < TimeSpan.FromHours(1))
                return value.Page;
            recent.Remove(id);
            return fallback ?? new Uri(Canonical(id));
        }
    }

    internal void Remember(string id, Uri page)
    {
        lock (recent)
        {
            if (recent.Count >= 256) recent.Remove(recent.MinBy(x => x.Value.Created).Key);
            recent[id] = (page, Stopwatch.GetTimestamp());
        }
    }

    internal void Clear() { lock (recent) recent.Clear(); }
}
