using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace VideoDownload.Providers.Bilibili;

internal sealed class ContentMissing() : InvalidOperationException("内容已删除、链接已失效或当前不可见。");

/// <summary>
/// 仅供本站响应映射使用。可选字段缺失时返回空值，关键标识、权限和完整性还要由业务入口检查。
/// </summary>
internal static class ReadJson
{
    public static string S(this JsonNode? n, string field) =>
        (n as JsonObject)?[field]?.ToString() ?? "";

    public static long N(this JsonNode? n, string field) =>
        long.TryParse(n.S(field), out var i) ? i : 0;

    public static bool Flag(this JsonNode? n, string field) => n.S(field) is "1" or "true";

    public static IEnumerable<JsonObject> Rows(this JsonNode? n, string field) =>
        ((n as JsonObject)?[field] as JsonArray)?.OfType<JsonObject>() ?? [];
}

/// <summary>
/// B 站共享网络客户端。关闭自动 Cookie 与自动重定向，按请求目的控制身份传递。
/// 接口请求按需携带登录状态，媒体和图片请求只使用各自的资源地址。
/// </summary>
public sealed partial class BiliApi : IDisposable
{
    internal readonly HttpClient Client;
    internal readonly HttpClient MediaClient;
    private string cookieValue = "";
    internal string Cookie
    {
        get => Volatile.Read(ref cookieValue);
        set
        {
            lock (catalogLock)
            {
                Volatile.Write(ref cookieValue, value);
                catalogVersion++;
                cache.Clear();
                pending.Clear();
            }
        }
    }
    private string? mixin;
    private DateTime expires;

    // 目录、预检和执行共享同一请求节奏。媒体内容有独立的传输管线，不占用这个锁。
    private readonly SemaphoreSlim requests = new(1, 1);
    private DateTimeOffset retryAt;
    private string rejection = "";
    private const string ApiRoot = "https://api.bilibili.com";

    internal BiliDownloadPolicy Policy { get; }

    public BiliApi() : this(BiliDownloadPolicy.Default) { }

    public BiliApi(BiliDownloadPolicy policy) : this(Handler(DecompressionMethods.All), policy)
    {
        // API、字幕、弹幕等仍按 HTTP 编码解压。Range 必须读取未转换的原始字节。
        MediaClient = CreateClient(Handler(DecompressionMethods.None));
    }

    private static HttpClientHandler Handler(DecompressionMethods compression) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = compression,
    };

    public BiliApi(HttpMessageHandler handler, BiliDownloadPolicy? policy = null)
    {
        Policy = policy ?? BiliDownloadPolicy.Default;
        Policy.Validate();
        Client = CreateClient(handler);
        MediaClient = Client;
    }

    private static HttpClient CreateClient(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
        );
        client.DefaultRequestHeaders.Referrer = new("https://www.bilibili.com/");
        return client;
    }

    public void Dispose()
    {
        if (MediaClient != Client)
            MediaClient.Dispose();
        Client.Dispose();
    }

    /// <summary>
    /// 只向固定的站点接口域名附带身份。校验新账号时可以显式传入候选凭据，成功前不替换现有会话。
    /// </summary>
    internal async Task<JsonObject> Raw(string path, CancellationToken ct, string? cookie = null,
        Uri? source = null, string host = ApiRoot)
    {
        await requests.WaitAsync(ct);
        try
        {
            // 批量选择会触发多次规格查询。遇到临时拒绝，后续请求在本地立即失败，
            // 交给用户稍后重试。不能把这一情况解释成登录失效，更不能清除已有身份。
            if (DateTimeOffset.UtcNow < retryAt)
                throw new SiteBusy(rejection);
            return await Request(path, ct, cookie, source, host);
        }
        finally
        {
            requests.Release();
        }
    }

    private sealed class SiteBusy(string message) : Exception(message);

    private async Task<JsonObject> Request(string path, CancellationToken ct, string? cookie, Uri? source, string host)
    {
        if (host is not (ApiRoot or "https://www.bilibili.com" or "https://api.live.bilibili.com")
            || !path.StartsWith('/') || path.StartsWith("//") || path.Contains('\\'))
            throw new ArgumentException("无效的站点 API 地址。");
        using var request = new HttpRequestMessage(HttpMethod.Get, host + path);
        if (source != null)
            request.Headers.Referrer = source;
        var value = cookie ?? Cookie;
        if (value.Length > 0)
            request.Headers.Add("Cookie", value);
        using var response = await Client.SendAsync(request, ct);
        SiteBusy Block(string reason)
        {
            var retry = response.Headers.RetryAfter;
            var now = DateTimeOffset.UtcNow;
            retryAt = retry?.Date ?? now + (retry?.Delta ?? TimeSpan.FromMinutes(1));
            rejection = $"哔哩哔哩暂时拒绝请求（{reason}），请稍后重试。";
            return new SiteBusy(rejection);
        }
        if (
            response.StatusCode
            is HttpStatusCode.PreconditionFailed
                or HttpStatusCode.TooManyRequests
        )
            throw Block($"HTTP {(int)response.StatusCode}");
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new ContentMissing();
        response.EnsureSuccessStatusCode();
        var root =
            JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject
            ?? throw new JsonException();
        if (root.N("code") is -352 or -412)
            throw Block(root.S("code"));
        return root;
    }

    /// <summary>
    /// 将常见站点响应映射为登录阻塞、无权限和普通请求失败。已有身份被拒绝时避免循环弹出登录。
    /// </summary>
    internal async Task<JsonObject> Get(string path, CancellationToken ct, Uri? source = null, string host = ApiRoot, bool requireAccount = false)
    {
        var cookie = Cookie;
        if (requireAccount && cookie.Length == 0)
            throw new LoginRequired("请登录后查看已授权的回放。");
        var root = await Raw(path, ct, cookie, source, host);
        var code = root.N("code");
        // 已保存的身份可能失效。公开资源仍可按访客权限使用，身份保护的资源继续进入登录流程。
        if (code == -101 && cookie.Length > 0 && !requireAccount)
        {
            root = await Raw(path, ct, "", source, host);
            code = root.N("code");
        }
        if (code == -101)
            throw new LoginRequired("请登录后重试，已有身份可能已过期。");
        if (code is -404 or 4511001 or 7201006 or 7201009 || code == 202 && host == "https://api.live.bilibili.com")
            throw new ContentMissing();
        var message = root.S("message") is { Length: > 0 } value ? value : root.S("msg");
        if (code != 0 && (message.Contains("地区") || message.Contains("区域")))
            throw new InvalidOperationException("该资源有地区限制。");
        if (code != 0 && (message.Contains("付费") || message.Contains("购买")))
            throw new InvalidOperationException("当前账号未取得该资源的付费观看权限。");
        if (code != 0 && message.Contains("会员"))
            throw new InvalidOperationException("当前资源需要相应的会员权限。");
        if (code is -403 or -10403 or 301)
        {
            throw new InvalidOperationException("当前访问权限不足，站点未返回可用资源。");
        }
        if (code != 0)
            throw new InvalidOperationException($"站点请求失败（错误码 {code}），请稍后重试。");
        return root["data"] as JsonObject
            ?? root["result"] as JsonObject
            ?? throw new JsonException();
    }

    // Web 播放与字幕接口共用站点返回的密钥。这里的索引只取最终混合键所需的前 32 位。
    private static readonly int[] Index =
    [
        46,
        47,
        18,
        2,
        53,
        8,
        23,
        32,
        15,
        50,
        10,
        31,
        58,
        3,
        45,
        35,
        27,
        43,
        5,
        49,
        33,
        9,
        42,
        19,
        29,
        28,
        14,
        39,
        12,
        38,
        41,
        13,
    ];

    /// <summary>
    /// 使用当前站点 Web 接口所需的查询签名。调用方只传入内部生成的数字参数。
    /// 请求时间与签名每次计算，短时缓存的是混合键，不缓存可下载地址。
    /// </summary>
    internal async Task<JsonObject> Signed(string endpoint, string query, CancellationToken ct)
    {
        if (mixin == null || DateTime.UtcNow >= expires)
        {
            var nav = (await Raw("/x/web-interface/nav", ct))["data"];
            var img = nav?["wbi_img"];
            var key =
                Path.GetFileNameWithoutExtension(img.S("img_url"))
                + Path.GetFileNameWithoutExtension(img.S("sub_url"));
            if (key.Length < 64)
                throw new InvalidOperationException("无法取得站点播放信息，请稍后重试。");
            mixin = new string(Index.Select(i => key[i]).ToArray());
            expires = DateTime.UtcNow.AddMinutes(25);
        }
        var ordered = string.Join(
            '&',
            (query + "&wts=" + DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                .Split('&')
                .OrderBy(pair => pair.Split('=')[0], StringComparer.Ordinal)
        );
        var signature = Convert.ToHexStringLower(
            MD5.HashData(Encoding.UTF8.GetBytes(ordered + mixin))
        );
        return await Get($"{endpoint}?{ordered}&w_rid={signature}", ct);
    }

    /// <summary>
    /// 媒体、字幕和封面的地址来自外部响应。只接受已知资源域和标准端口，统一使用 HTTPS。
    /// </summary>
    internal static Uri? TryAsset(string raw)
    {
        try { return Asset(raw); }
        catch (InvalidOperationException) { return null; }
    }

    public static Uri Asset(string raw)
    {
        if (raw.StartsWith("//"))
            raw = "https:" + raw;
        if (
            !Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            || uri.UserInfo.Length != 0
            || uri.Scheme is not ("http" or "https")
            || !uri.IsDefaultPort
            || !new[]
            {
                ".bilivideo.com",
                ".bilivideo.cn",
                ".hdslb.com",
                ".bilibili.com",
                ".biliimg.com",
                ".akamaized.net",
                ".bilivideo.net",
                ".biliapi.net",
            }.Any(s => uri.Host.EndsWith(s, StringComparison.OrdinalIgnoreCase))
        )
            throw new InvalidOperationException("媒体地址无效或来源不受支持。");
        return new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri;
    }
}
