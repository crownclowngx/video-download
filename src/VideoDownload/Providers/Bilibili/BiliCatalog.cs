using System.Text.RegularExpressions;
using System.Web;

namespace VideoDownload.Providers.Bilibili;

/// <summary>
/// 站点内部使用的稳定定位信息。普通投稿依靠 Aid 和 Cid 定位，剧集还需 Ep 和 Season。
/// Kind 区分主媒体、封面和字幕。最后一段保留语言标识或去掉查询参数的封面路径。
/// </summary>
internal record Part(
    long Aid,
    long Cid,
    long Ep,
    long Season,
    long Seconds,
    string Kind = "media",
    string Language = ""
)
{
    public string Key => $"{Aid}:{Cid}:{Ep}:{Season}:{Seconds}:{Kind}:{Language}";

    /// <summary>
    /// 最多拆分七段，避免封面地址中的冒号被误当作字段分隔符。
    /// </summary>
    public static Part Read(string key)
    {
        var a = key.Split(':', 7);
        return new(
            long.Parse(a[0]),
            long.Parse(a[1]),
            long.Parse(a[2]),
            long.Parse(a[3]),
            long.Parse(a[4]),
            a[5],
            a[6]
        );
    }
}

/// <summary>
/// 将站点入口映射到通用资源树。只决定内容、定位和默认选择，实际下载地址在执行前获取。
/// </summary>
public sealed class BiliCatalog(BiliApi api)
{
    internal static readonly OutputProfile VideoProfile = new(
        "playback",
        Modes: [MediaMode.VideoAndAudio, MediaMode.Video, MediaMode.Audio],
        Containers: [new("MP4", "MP4", "mp4"), new("MKV", "MKV", "mkv")],
        AudioFiles: [
            new("", "自动", "m4a"), new("AAC", "AAC", "m4a"),
            new("FLAC", "FLAC", "flac"), new("E-AC-3", "E-AC-3", "eac3"),
        ]
    );

    private static readonly Regex Id = new(
        @"^(BV[0-9a-z]{10}|(?:av|ss|ep|md)\d+)$",
        RegexOptions.IgnoreCase
    );

    private static bool Host(Uri uri) =>
        uri.Scheme is "http" or "https"
        && uri.IsDefaultPort
        && uri.UserInfo.Length == 0
        && uri.Host
            is "www.bilibili.com"
                or "bilibili.com"
                or "m.bilibili.com"
                or "b23.tv"
                or "www.b23.tv";

    public bool Matches(string text) =>
        Id.IsMatch(text.Split('?')[0])
        || Uri.TryCreate(text, UriKind.Absolute, out var u) && Host(u);

    /// <summary>
    /// 接受编号、视频页、剧集页及短链。每次跟随短链之前检查目标主机，限制重定向次数。
    /// 入口和分 P 参数必须明确有效，失效的分 P 不得悄悄回到第一项。
    /// </summary>
    public async Task<Catalog> Resolve(string input, CancellationToken ct)
    {
        var text = input.Trim();
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            for (var i = 0; i < 5 && uri.Host.EndsWith("b23.tv"); i++)
            {
                if (!Host(uri))
                    throw new InvalidOperationException("短链无效。");
                using var response = await api.Client.GetAsync(
                    new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri,
                    HttpCompletionOption.ResponseHeadersRead,
                    ct
                );
                uri = new Uri(
                    uri,
                    response.Headers.Location
                        ?? throw new InvalidOperationException("无法展开短链接。")
                );
            }
            if (
                !Host(uri)
                || !Regex.IsMatch(
                    uri.AbsolutePath,
                    "^/(video|bangumi/(play|media))/[^/]+/?$",
                    RegexOptions.IgnoreCase
                )
            )
                throw new InvalidOperationException("请使用具体视频或剧集的链接。");
            text = uri.AbsolutePath.TrimEnd('/').Split('/').Last() + uri.Query;
        }
        var pieces = text.Split('?', 2);
        if (!Id.IsMatch(pieces[0]))
            throw new InvalidOperationException("视频编号无效。");
        var id = pieces[0];
        var number = pieces.Length == 2 ? HttpUtility.ParseQueryString(pieces[1])["p"] : null;
        if (number != null && (!int.TryParse(number, out var p) || p <= 0))
            throw new InvalidOperationException("分 P 编号无效。");
        return id[..2].ToLowerInvariant() switch
        {
            "bv" => await Video("bvid=BV" + id[2..], number, ct),
            "av" => await Video("aid=" + id[2..], number, ct),
            _ => await Season(id.ToLowerInvariant(), ct),
        };
    }

    internal Task<JsonObject> View(string query, CancellationToken ct) =>
        api.Get("/x/web-interface/view?" + query, ct);

    /// <summary>
    /// 保留用户命中的视频详情。合集接口常只给每条作品的代表片段，
    /// 其余作品延迟请求完整的分 P 列表，避免在首次打开时遍历整个合集。
    /// </summary>
    private async Task<Catalog> Video(string query, string? number, CancellationToken ct)
    {
        var data = await View(query, ct);
        var aid = data.N("aid");
        var title = data.S("title");
        if (aid <= 0 || title == "")
            throw new InvalidOperationException("未取得视频信息。");
        var season = data["ugc_season"];
        // 同一作品可能在合集的不同区域重复列出。当前层按作品去重，再按各自的分 P 展开。
        var list = season
            .Rows("sections")
            .SelectMany(s => s.Rows("episodes"))
            .Where(e => e.N("aid") > 0)
            .DistinctBy(e => e.N("aid"))
            .ToArray();
        var nested = list.Length > 0;
        var root = new Node("root", nested ? season.S("title") : title) { Folder = "root" };
        var current = nested ? new Node("v" + aid, title) { Folder = "work" } : root;
        current.Children.AddRange(Pages(data));
        if (nested)
        {
            foreach (var episode in list)
            {
                var other = episode.N("aid");
                root.Children.Add(
                    other == aid
                        ? current
                        : new Node("v" + other, episode.S("title"))
                        {
                            Folder = "work",
                            LoadPage = async token => new ChildPage(Pages(await View("aid=" + other, token))),
                        }
                );
            }
            if (!root.Children.Contains(current))
                root.Children.Insert(0, current);
        }
        var focus =
            number == null
                ? current
                : current.Children.FirstOrDefault(n => n.Label == "P" + int.Parse(number))
                    ?? throw new InvalidOperationException($"未找到 P{number}，请核对链接。");
        // 先校验链接指定的页号，单页作品的合法入口统一定位到视频本身。
        if (focus.InlineWithParent)
            focus = current;
        // 把业务术语和目标节点一起交给选择页，选择页只根据标识切换子树。
        List<Scope> scopes = [];
        if (focus != current && current.Children.Count > 1)
            scopes.Add(new("仅当前 P", focus.Id));
        if (nested || scopes.Count > 0)
            scopes.Add(new("整条视频", current.Id));
        if (nested)
            scopes.Add(new("整个合集", root.Id));
        var source =
            "https://www.bilibili.com/video/"
            + data.S("bvid")
            + (number == null ? "" : "?p=" + number);
        return new(
            "bili",
            root.Title,
            source,
            Image(data.S("pic")),
            root,
            focus.Id,
            [focus.Id],
            scopes.ToArray(),
            nested
                ? [new("root", "新建合集文件夹"), new("work", "按视频分文件夹")]
                : [new("root", "新建视频文件夹", current.Children.Count > 1)]
        );
    }

    /// <summary>
    /// 优先使用接口提供的原始页号。单页没有单独标题时沿用作品标题。
    /// </summary>
    private List<Node> Pages(JsonObject data)
    {
        var pages = data.Rows("pages").ToList();
        if (pages.Count == 0)
            pages.Add(data);
        return pages
            .Select(
                (page, i) =>
                {
                    var index = page.N("page") > 0 ? page.N("page") : i + 1;
                    return Item(
                        new(data.N("aid"), page.N("cid"), 0, 0, page.N("duration")),
                        pages.Count == 1 ? data.S("title") : page.S("part"),
                        "P" + index,
                        pages.Count == 1 ? null : index.ToString("D2"),
                        data.S("pic"),
                        singleVideo: pages.Count == 1
                    );
                }
            )
            .ToList();
    }

    /// <summary>
    /// MD 先换取整季编号。EP 入口只勾选命中的剧集，整季入口选择根节点。
    /// 正片和附加区按剧集标识去重，尚未发布的条目保留位置但不能提交。
    /// </summary>
    private async Task<Catalog> Season(string id, CancellationToken ct)
    {
        var ep = id.StartsWith("ep");
        var num = long.Parse(id[2..]);
        if (id.StartsWith("md"))
            num = (await api.Get("/pgc/review/user?media_id=" + num, ct))["media"].N("season_id");
        var data = await api.Get(
            "/pgc/view/web/season?" + (ep ? "ep_id=" : "season_id=") + num,
            ct
        );
        var root = new Node(
            "season",
            data.S("season_title") is { Length: > 0 } t ? t : data.S("title")
        )
        {
            Folder = "season",
        };
        var all = data.Rows("episodes")
            .Concat(data.Rows("section").SelectMany(s => s.Rows("episodes")));
        Node? focus = null;
        var seen = new HashSet<long>();
        foreach (var row in all)
        {
            var eid = row.N("ep_id") > 0 ? row.N("ep_id") : row.N("id");
            if (!seen.Add(eid))
                continue;
            var title = row.S("long_title");
            var part = new Part(
                row.N("aid"),
                row.N("cid"),
                eid,
                data.N("season_id"),
                row.N("duration") / 1000
            );
            var node = Item(
                part,
                title.Length == 0 ? row.S("title") : title,
                row.S("title"),
                seen.Count.ToString("D2"),
                row.S("cover")
            );
            root.Children.Add(node);
            if (ep && eid == num)
                focus = node;
        }
        if (root.Children.Count == 0 || (ep && focus == null))
            throw new InvalidOperationException("没有找到指定剧集。");
        return new(
            "bili",
            root.Title,
            "https://www.bilibili.com/bangumi/play/" + (ep ? "ep" : "ss") + num,
            Image(data.S("cover")),
            root,
            focus?.Id,
            [focus?.Id ?? root.Id],
            focus == null ? [] : [new("当前集", focus.Id), new("整季", root.Id)],
            [new("season", "新建剧集文件夹")]
        );
    }

    private static string? Image(string url)
    {
        if (url.Length == 0)
            return null;
        try
        {
            return BiliApi.Asset(url).GetLeftPart(UriPartial.Path);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// 为一个可计数的内容建立最终文件。正文、封面和所有语言的字幕共用计数标识。
    /// 正文立即可见，封面默认关闭，字幕仅在展开或提交选中范围前查询。
    /// </summary>
    private Node Item(
        Part part,
        string title,
        string label,
        string? number,
        string pic,
        bool singleVideo = false
    )
    {
        var id = $"{part.Aid}.{part.Cid}.{part.Ep}";
        var node = new Node(id, title)
        {
            Number = number,
            Label = label,
            InlineWithParent = singleVideo,
            OptionalType = new(new("bili", "subtitle"), "字幕"),
            LoaderSite = "bili",
            Note =
                part.Seconds <= 0
                    ? null
                    : TimeSpan
                        .FromSeconds(part.Seconds)
                        .ToString(part.Seconds >= 3600 ? @"h\:mm\:ss" : @"mm\:ss"),
        };
        if (part.Aid <= 0 || part.Cid <= 0)
        {
            node.Note = "暂不可用";
            return node;
        }
        var media = new Resource(
            "bili",
            part.Key,
            "视频",
            "mp4",
            id,
            part.Ep > 0 ? "集" : singleVideo ? "条视频" : "P",
            TypeId: "video",
            Media: true
        ) { Profile = VideoProfile };
        node.Children.Add(new Node(id + ".media", title) { File = media });
        if (Image(pic) is { } image)
        {
            var suffix = Path.GetExtension(image).TrimStart('.').ToLowerInvariant();
            if (suffix is "jpg" or "jpeg" or "png" or "webp" or "avif")
                node.Children.Add(
                    new Node(id + ".cover", title)
                    {
                        File = media with
                        {
                            Key = (part with { Kind = "cover", Language = image }).Key,
                            Type = "封面",
                            TypeId = "cover",
                            Profile = null,
                            Extension = suffix,
                            Media = false,
                            Default = false,
                        },
                    }
                );
        }
        // 字幕地址有时效性。树里只留语言和资源标识，执行时重新查询实际地址。
        node.LoadPage = async token =>
        {
            var tracks = await Subtitles(part, token);
            var subtitles = tracks
                .DistinctBy(s => s.S("lan"))
                .Select(s =>
                {
                    var lang = s.S("lan");
                    return new Node(
                        id + ".sub." + lang,
                        title + (tracks.Count > 1 ? "." + lang : "")
                    )
                    {
                        Label = s.S("lan_doc"),
                        File = media with
                        {
                            Key = (part with { Kind = "srt", Language = lang }).Key,
                            Type = "字幕",
                            TypeId = "subtitle",
                            Profile = null,
                            Extension = "srt",
                            Media = false,
                        },
                    };
                })
                .ToList();
            return new ChildPage(subtitles);
        };
        return node;
    }

    /// <summary>
    /// 获取当前身份下实际能取得的字幕轨道。没有可用地址的条目不加入下载清单。
    /// </summary>
    internal async Task<List<JsonObject>> Subtitles(Part p, CancellationToken ct)
    {
        var data = await api.Signed("/x/player/wbi/v2", $"aid={p.Aid}&cid={p.Cid}", ct);
        return data["subtitle"]
            .Rows("subtitles")
            .Where(n => n.S("subtitle_url").Length > 0)
            .ToList();
    }
}
