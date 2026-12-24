using System.Net;

namespace VideoDownload.Infrastructure.Extraction;

/// <summary>仅为指定解析器的一次 HTTPS 页面请求组装管道消息。调用方负责身份复验。</summary>
internal sealed class SiteGrant(ExtractionScope allowed, Uri target, CookieContainer session, string? expectedIdentity = null)
{
    private int used;
    private readonly long created = Stopwatch.GetTimestamp();

    internal byte[] Bind(byte[] message, ExtractionScope? scope, Uri? page)
    {
        if (Interlocked.Exchange(ref used, 1) != 0 || !ReferenceEquals(allowed, scope)
            || target != page || target.Scheme != "https" || !target.IsDefaultPort || target.UserInfo != ""
            || Stopwatch.GetElapsedTime(created) > TimeSpan.FromSeconds(15))
            throw new ExtractionException(ExtractionError.Blocked);
        var cookies = session.GetCookies(target).Cast<Cookie>().Where(c => !c.Expired).ToArray();
        if (cookies.Length == 0) throw new ExtractionException(ExtractionError.Restricted);
        var payload = JsonNode.Parse(message)!.AsObject();
        if (expectedIdentity != null) payload["expectedIdentity"] = expectedIdentity;
        payload["session"] = JsonSerializer.SerializeToNode(cookies.Select(c =>
            new { name = c.Name, value = c.Value, path = c.Path }));
        var result = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (result.Length <= 16384) return result;
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(result);
        throw new ExtractionException(ExtractionError.Limit);
    }
}
