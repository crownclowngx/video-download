using System.Globalization;
using System.Net;

namespace VideoDownload.Providers.YouTube;

internal readonly record struct CookieChanges(int Accepted, int Added, int ValueChanged, int ExpiryOnly, int Removed);

// 仅处理官网首页的白名单项。每次生成独立快照，在途解析不会看到半次轮换。
internal static class YouTubeCookies
{
    internal static CookieContainer Create(IEnumerable<Cookie> cookies)
    {
        var jar = new CookieContainer(128, 128, 8192);
        foreach (var cookie in cookies)
            jar.Add(cookie);
        return jar;
    }

    internal static Cookie Make(string name, string value, DateTime until) =>
        new(name, value, "/", YouTubeBrowser.Home.Host) { Secure = true, HttpOnly = true, Expires = until };

    internal static CookieContainer Update(CookieContainer original, HttpResponseMessage response, out CookieChanges changes)
    {
        changes = default;
        if (!response.Headers.TryGetValues("Set-Cookie", out var headers)) return original;
        var items = original.GetCookies(YouTubeBrowser.Home).Cast<Cookie>().ToDictionary(c => c.Name);
        var before = new Dictionary<string, Cookie>(items);
        int accepted = 0;
        var changed = false;
        foreach (var header in headers)
        {
            if (Parse(header) is not { } cookie) continue;
            accepted++;
            if (cookie.Expired || cookie.Value.Length == 0)
                changed |= items.Remove(cookie.Name);
            else if (!items.TryGetValue(cookie.Name, out var old)
                || old.Value != cookie.Value || old.Expires != cookie.Expires)
            {
                items[cookie.Name] = cookie;
                changed = true;
            }
        }
        // 同名响应可重复覆盖。统计整轮前后的净变化，不把只续期算成换值。
        int added = 0, replaced = 0, renewed = 0;
        foreach (var (name, cookie) in items)
        {
            if (!before.TryGetValue(name, out var old)) added++;
            else if (old.Value != cookie.Value) replaced++;
            else if (old.Expires != cookie.Expires) renewed++;
        }
        changes = new(accepted, added, replaced, renewed, before.Count + added - items.Count);
        return changed ? Create(items.Values) : original;
    }

    // 仅接受本应用能无损表示的子集。Max-Age 优先，缺少有效期的项只在内存中使用。
    private static Cookie? Parse(string header)
    {
        if (header.Length > 8192) return null;
        var parts = header.Split(';', StringSplitOptions.TrimEntries);
        var pair = parts[0].Split('=', 2);
        if (pair.Length != 2 || !YouTubeBrowser.Allowed(pair[0])
            || pair[1].Any(c => c is < '!' or > '~' or ',' or '"' or '\\')) return null;
        var expires = DateTime.MinValue;
        int? maxAge = null;
        bool secure = false;
        foreach (var part in parts.Skip(1))
        {
            var attr = part.Split('=', 2, StringSplitOptions.TrimEntries);
            var value = attr.Length == 2 ? attr[1] : "";
            switch (attr[0].ToLowerInvariant())
            {
                case "domain":
                    if (value.ToLowerInvariant() is not ("youtube.com" or ".youtube.com"
                        or "www.youtube.com" or ".www.youtube.com")) return null;
                    break;
                case "path":
                    if (value != "/") return null;
                    break;
                case "partitioned": return null;
                case "secure": secure = attr.Length == 1; break;
                case "max-age":
                    if (!int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var age))
                        return null;
                    maxAge = age;
                    break;
                case "expires":
                    if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var date)) return null;
                    expires = date.UtcDateTime;
                    break;
            }
        }
        if (pair[0].StartsWith("__Secure-", StringComparison.Ordinal) && !secure) return null;
        if (maxAge.HasValue) expires = DateTime.UtcNow.AddSeconds(maxAge.Value);
        return Make(pair[0], pair[1], expires);
    }
}
