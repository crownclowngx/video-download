using System.Text.RegularExpressions;
using System.Web;

namespace VideoDownload.Providers.Bilibili;

/// <summary>
/// 负责 B 站输入的本地识别和 URL 字段解析。调用方先在这里识别裸编号或分享文本，
/// 再由目录适配器展开短链和请求站点详情。本类的结果可用于路由，资源可用性仍由站点响应决定。
/// </summary>
internal static partial class BiliUrlParser
{
    [GeneratedRegex(@"^(?:BV[0-9a-z]{10}|(?:av|ss|ep|md|au|am)[0-9]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"https?://[^\s<>""，。！？、；：）】》]+|(?<![a-z0-9])(?:BV[0-9a-z]{10}|(?:av|ss|ep|md|au|am)[0-9]+)(?![a-z0-9])(?:\?p=[0-9]+)?", RegexOptions.IgnoreCase)]
    private static partial Regex SharedInput();

    [GeneratedRegex(@"^/(?:video|bangumi/(?:play|media))/[^/]+$", RegexOptions.IgnoreCase)]
    private static partial Regex VideoPath();

    [GeneratedRegex(@"^/(?<owner>[0-9]+)/(?:lists/(?<list>[0-9]+)|channel/(?:collectiondetail|seriesdetail))/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SpacePath();

    /// <summary>检查裸编号的形状。数值范围、分 P 和剧集定位由目录解析时确认。</summary>
    public static bool IsId(string value) => IdPattern().IsMatch(value);

    private static bool IsVideoId(string value) => IsId(value)
        && !value.StartsWith("au", StringComparison.OrdinalIgnoreCase)
        && !value.StartsWith("am", StringComparison.OrdinalIgnoreCase);

    /// <summary>短链只在 b23.tv 的已知主机上展开。每次跳转仍需通过 Host 校验。</summary>
    public static bool IsShort(Uri uri) => uri.Host is "b23.tv" or "www.b23.tv";

    /// <summary>接收使用标准端口的站点页面，并排除含用户信息的地址。</summary>
    public static bool Host(Uri uri) =>
        uri.Scheme is "http" or "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && uri.Host is "www.bilibili.com" or "bilibili.com" or "m.bilibili.com"
            or "space.bilibili.com" or "live.bilibili.com" or "m.live.bilibili.com" or "link.bilibili.com" or "b23.tv" or "www.b23.tv";

    /// <summary>判断整段文本能否直接交给 B 站解析。分享文案交由 Extract 提取其中的候选地址。</summary>
    public static bool Matches(string text) =>
        !text.Any(char.IsWhiteSpace) && text.IndexOfAny(['，', '。', '！', '？', '、', '；', '：', '）', '】', '》']) < 0
        && (IsId(text.Split('?')[0])
            || Uri.TryCreate(text, UriKind.Absolute, out var uri) && Host(uri)
            && (IsShort(uri)
                || uri.Host == "space.bilibili.com" && SpacePath().IsMatch(uri.AbsolutePath)
                || (VideoPath().IsMatch(uri.AbsolutePath.TrimEnd('/')) && IsVideoId(uri.AbsolutePath.TrimEnd('/').Split('/')[^1]))
                || Extra(uri) != null || Collection(uri) != null));

    /// <summary>按出现顺序提取分享文本中的地址和裸编号，保留查询参数里的显式分 P。</summary>
    public static IEnumerable<string> Extract(string text) =>
        SharedInput().Matches(text).Select(m => m.Value.TrimEnd('.', ',', ';', '!', ')', ']', '”', '’'))
            .Where(Matches);

    [GeneratedRegex(@"^/cheese/(?:play|detail)/(ep|ss)([0-9]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex CoursePath();

    [GeneratedRegex(@"^/audio/(au|am)([0-9]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex AudioPath();

    [GeneratedRegex(@"^/record/(R[0-9a-z]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ReplayPath();

    public static (string Kind, string Id)? Extra(Uri uri)
    {
        var path = uri.AbsolutePath.TrimEnd('/');
        if (uri.Host is "live.bilibili.com" or "m.live.bilibili.com" or "link.bilibili.com")
        {
            var replay = ReplayPath().Match(path);
            if (uri.Host is "live.bilibili.com" or "m.live.bilibili.com")
            {
                if (replay.Success)
                    return ("record", replay.Groups[1].Value);
                if (long.TryParse(path.TrimStart('/'), out var room) && room > 0)
                    return ("room", room.ToString());
                if (path == "/p/html/live-app-playback/index.html")
                    return ("my-records", "");
            }
            if (path is "/web-cut/quick-publish.html" or "/web-cut/quick-publish-mobile.html" or "/web-cut/index.html")
            {
                var q = HttpUtility.ParseQueryString(uri.Query);
                if (long.TryParse(q["live_key"], out var key) && key > 0
                    && long.TryParse(q["start_time"], out var start) && start > 0
                    && long.TryParse(q["end_time"], out var end) && end > start)
                {
                    var anchor = long.TryParse(q["anchor_id"], out var uid) && uid > 0 ? uid : 0;
                    return ("slice", $"{key}~{start}~{end}~{anchor}");
                }
            }
            if (uri.Host == "link.bilibili.com" && path is "" or "/p/center/index" or "/p/center/index.html"
                && uri.Fragment.Split('?')[0] == "#/user-center/my-record")
                return ("my-records", "");
            return null;
        }
        if (uri.Host is not ("www.bilibili.com" or "bilibili.com" or "m.bilibili.com"))
            return null;
        var course = CoursePath().Match(path);
        if (course.Success)
            return ("course-" + course.Groups[1].Value.ToLowerInvariant(), course.Groups[2].Value);
        var audio = AudioPath().Match(path);
        return audio.Success ? (audio.Groups[1].Value.ToLowerInvariant(), audio.Groups[2].Value) : null;
    }

    /// <summary>从已校验的投稿或剧集页面路径提取末段编号，调用方继续验证查询参数。</summary>
    public static string Video(Uri uri)
    {
        var path = uri.AbsolutePath.TrimEnd('/');
        if (!VideoPath().IsMatch(path) || !IsVideoId(path.Split('/')[^1]))
            throw new InvalidOperationException("请使用具体视频、剧集、合集或系列的链接。");
        return path.Split('/')[^1];
    }

    /// <summary>
    /// 解析新版列表页与旧版合集、系列入口。返回 UP 主与目录编号，Series 决定使用哪种分页接口。
    /// 路径不属于目录入口或缺少合法编号时返回 null。
    /// </summary>
    public static (long Owner, long List, bool Series)? Collection(Uri uri)
    {
        var path = uri.AbsolutePath.TrimEnd('/');
        var query = HttpUtility.ParseQueryString(uri.Query);
        var match = SpacePath().Match(path);
        var series = path.EndsWith("/seriesdetail", StringComparison.OrdinalIgnoreCase)
            || query["type"] == "series";
        var owner = match.Success ? match.Groups["owner"].Value
            : path.StartsWith("/list/", StringComparison.Ordinal) ? path[6..] : "";
        var list = match.Groups["list"].Success ? match.Groups["list"].Value
            : query["sid"] ?? query["season_id"] ?? query["series_id"];
        return long.TryParse(owner, out var mid) && mid > 0 && long.TryParse(list, out var id) && id > 0
            ? (mid, id, series || query["series_id"] != null) : null;
    }
}
