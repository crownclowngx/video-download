using System.Web;

namespace VideoDownload.Providers.Bilibili;

/// <summary>
/// 站点内部使用的稳定定位信息。普通投稿依靠 Aid 和 Cid 定位，剧集还需 Ep 和 Season。
/// Kind 标识正文或附件类型。需要二次定位时，最后一段保存字幕轨道标识或去掉查询参数的封面路径。
/// </summary>
internal enum BiliSource { Video, Course, CoursePreview, Music, Replay, Interactive, ReplaySlice }

internal record Part(
    long Aid,
    long Cid,
    long Ep,
    long Season,
    long Seconds,
    string Kind = "media",
    string Language = "",
    BiliSource Source = BiliSource.Video,
    string Context = ""
)
{
    public string Key
    {
        get
        {
            var value = $"{Aid}:{Cid}:{Ep}:{Season}:{Seconds}:{Kind}:{Language}";
            return Source == BiliSource.Video ? value : $"{Source}/{Context}/{value}";
        }
    }
    public bool Course => Source is BiliSource.Course or BiliSource.CoursePreview;

    /// <summary>
    /// 最多拆分七段，避免封面地址中的冒号被误当作字段分隔符。
    /// </summary>
    public static Part Read(string key)
    {
        var source = BiliSource.Video;
        var context = "";
        var prefix = key.IndexOf('/');
        if (prefix > 0 && Enum.TryParse(key[..prefix], out BiliSource type))
        {
            var second = key.IndexOf('/', prefix + 1);
            context = key[(prefix + 1)..second];
            source = type;
            key = key[(second + 1)..];
        }
        var a = key.Split(':', 7);
        return new(
            long.Parse(a[0]),
            long.Parse(a[1]),
            long.Parse(a[2]),
            long.Parse(a[3]),
            long.Parse(a[4]),
            a[5], a[6], source, context
        );
    }
}

/// <summary>
/// 将站点入口映射到通用资源树。只决定内容、定位和默认选择，实际下载地址在执行前获取。
/// </summary>
public sealed partial class BiliCatalog(BiliApi api)
{
    internal static readonly OutputProfile VideoProfile = PlaybackProfile("playback", true);

    private static OutputProfile PlaybackProfile(string id, bool chapters)
    {
        OutputChoice[] containers = [new("MP4", "MP4", "mp4"), new("MKV", "MKV", "mkv")];
        return new(id, Media: new([
            new(MediaMode.VideoAndAudio, containers, CanEmbedChapters: chapters),
            new(MediaMode.Video, containers, CanEmbedChapters: chapters),
            new(MediaMode.Audio, NativeFiles: [
                new("", "自动", "m4a"), new("AAC", "AAC", "m4a"),
                new("FLAC", "FLAC", "flac"), new("E-AC-3", "E-AC-3", "eac3"),
            ]),
        ]));
    }

    private static readonly OutputProfile SubtitleProfile = new("subtitle",
        Formats: [new("srt", "SRT", "srt"), new("ass", "ASS", "ass"), new("json", "原始 JSON", "json")]);
    private static readonly OutputProfile DanmakuProfile = new("danmaku",
        Formats: [new("xml", "XML", "xml"), new("ass", "ASS", "ass")]);

    public bool Matches(string text) => BiliUrlParser.Matches(text);

    /// <summary>
    /// 接受编号、视频页、剧集页及短链。每次跟随短链之前检查目标主机，限制重定向次数。
    /// 入口和分 P 参数必须明确有效，失效的分 P 不得悄悄回到第一项。
    /// </summary>
    public async Task<Catalog> Resolve(string input, CancellationToken ct)
    {
        var text = input.Trim();
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            for (var i = 0; i < 5 && BiliUrlParser.IsShort(uri); i++)
            {
                if (!BiliUrlParser.Host(uri))
                    throw new InvalidOperationException("短链无效。");
                using var response = await api.Client.GetAsync(
                    new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri,
                    HttpCompletionOption.ResponseHeadersRead,
                    ct
                );
                if ((int)response.StatusCode is < 300 or >= 400)
                    throw new InvalidOperationException("短链接已失效或暂时无法展开。");
                uri = new Uri(
                    uri,
                    response.Headers.Location
                        ?? throw new InvalidOperationException("无法展开短链接。")
                );
            }
            if (!BiliUrlParser.Host(uri) || BiliUrlParser.IsShort(uri))
                throw new InvalidOperationException("短链目标无效或重定向过多。");
            if (BiliUrlParser.Extra(uri) is { } extra)
                return await ResolveExtra(extra.Kind, extra.Id, ct);
            if (BiliUrlParser.Collection(uri) is { } collection)
                return await Collection(collection.Owner, collection.List, collection.Series, ct);
            text = BiliUrlParser.Video(uri) + uri.Query;
        }
        var pieces = text.Split('?', 2);
        if (!BiliUrlParser.IsId(pieces[0]))
            throw new InvalidOperationException("视频编号无效。");
        var id = pieces[0];
        var number = pieces.Length == 2 ? HttpUtility.ParseQueryString(pieces[1])["p"] : null;
        if (number != null)
        {
            if (!int.TryParse(number, out var page) || page <= 0 || !id.StartsWith("av", StringComparison.OrdinalIgnoreCase)
                && !id.StartsWith("bv", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("分 P 编号无效。");
            number = page.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (!id.StartsWith("bv", StringComparison.OrdinalIgnoreCase)
            && (!long.TryParse(id[2..], out var value) || value <= 0))
            throw new InvalidOperationException("视频编号无效。");
        return id[..2].ToLowerInvariant() switch
        {
            "bv" => await Video("bvid=BV" + id[2..], number, ct),
            "av" => await Video("aid=" + id[2..], number, ct),
            "au" or "am" => await ResolveExtra(id[..2].ToLowerInvariant(), id[2..], ct),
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
        if (data["rights"].Flag("is_stein_gate"))
            return await Interactive(data, number, ct);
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
                        : CollectionVideo(other, episode.S("title"))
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
                        singleVideo: pages.Count == 1,
                        description: data.S("desc")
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
        Node? focus = null;
        var seen = new HashSet<long>();
        var number = 0;
        // 先加入正片，再按站点提供的区块顺序加入特别篇。重复剧集保留最先出现的位置。
        void AddEpisodes(Node parent, IEnumerable<JsonObject> rows)
        {
            foreach (var row in rows)
            {
                var eid = row.N("ep_id") > 0 ? row.N("ep_id") : row.N("id");
                if (eid <= 0 || !seen.Add(eid))
                    continue;
                var title = row.S("long_title");
                var part = new Part(row.N("aid"), row.N("cid"), eid, data.N("season_id"), row.N("duration") / 1000);
                var node = Item(
                    part,
                    title.Length == 0 ? row.S("title") : title,
                    row.S("title"),
                    (++number).ToString("D2"),
                    row.S("cover"),
                    description: data.S("evaluate")
                );
                parent.Children.Add(node);
                if (ep && eid == num)
                    focus = node;
            }
        }
        var sections = data.Rows("section").ToArray();
        var main = sections.Length == 0 ? root : new Node("season-main", "正片");
        AddEpisodes(main, data.Rows("episodes"));
        if (main != root && main.Children.Count > 0)
            root.Children.Add(main);
        for (var i = 0; i < sections.Length; i++)
        {
            var section = sections[i];
            var group = new Node("season-extra-" + i, section.S("title") is { Length: > 0 } name
                ? name : "附加内容");
            AddEpisodes(group, section.Rows("episodes"));
            if (group.Children.Count > 0)
                root.Children.Add(group);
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

    /// <summary>保留已知图片域上的稳定路径，避免把服务器查询签名写进目录、任务或历史。</summary>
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
    /// 正文立即可见。附加文件按类型提供默认开关，字幕和章节共享延迟加载入口。
    /// </summary>
    private Node Item(
        Part part,
        string title,
        string label,
        string? number,
        string pic,
        bool singleVideo = false,
        string description = "",
        string? identity = null
    )
    {
        var countId = part.Source == BiliSource.Video ? $"{part.Aid}.{part.Cid}.{part.Ep}"
            : $"{part.Source}.{part.Aid}.{part.Cid}.{part.Ep}";
        var id = identity ?? countId;
        var node = new Node(id, title)
        {
            Number = number,
            Label = label,
            InlineWithParent = singleVideo,
            RefreshOnIdentityChange = true,
            OptionalTypes = [new(new("bili", "subtitle"), "字幕"), new(new("bili", "chapters"), "章节", false)],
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
            node.Note = part.Ep > 0 ? "尚未提供可播放的正片" : "视频已失效或暂不可用";
            return node;
        }
        var media = new Resource(
            "bili",
            part.Key,
            "视频",
            "mp4",
            countId,
            part.Course ? "课时" : part.Source == BiliSource.Interactive ? "片段" : part.Ep > 0 ? "集" : singleVideo ? "条视频" : "P",
            TypeId: "video",
            Media: true
        ) { Profile = VideoProfile };
        node.Children.Add(new Node(id + ".media", title) { File = media });
        Node Attachment(string kind, string label, string suffix, string name, bool enabled = false,
            OutputProfile? profile = null, string reference = "", string? detail = null) =>
            new(id + "." + kind + (reference.Length > 0 ? "." + reference : ""), name)
            {
                Label = detail,
                File = media with
                {
                    Key = (part with { Kind = kind, Language = reference }).Key,
                    Type = label, TypeId = kind, Extension = suffix, Media = false,
                    Default = enabled, Profile = profile, Previewable = true,
                },
            };
        node.Children.Add(Attachment("danmaku", "弹幕", "xml", title + ".弹幕", profile: DanmakuProfile));
        node.Children.Add(Attachment("metadata", "视频信息", "json", title + ".视频信息"));
        if (!string.IsNullOrWhiteSpace(description))
            node.Children.Add(Attachment("description", "简介", "txt", title + ".简介"));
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
                            Previewable = true,
                        },
                    }
                );
        }
        // 字幕地址有时效性。树里只留语言和资源标识，执行时重新查询实际地址。
        node.LoadPage = async token =>
        {
            var player = await Player(part, token);
            var tracks = Subtitles(player);
            var languages = tracks.ToLookup(s => s.S("lan"), StringComparer.OrdinalIgnoreCase);
            var additions = tracks.Select(s =>
                Attachment("subtitle", "字幕", "srt",
                    title + (tracks.Count <= 1 ? "" : "." + (languages[s.S("lan")].Count() > 1
                        ? SubtitleKey(s) : s.S("lan"))),
                    enabled: true, profile: SubtitleProfile, reference: SubtitleKey(s),
                    detail: s.S("lan_doc") + (s.Flag("ai_type") ? " · AI" : "")))
                .ToList();
            if (BiliAttachments.Chapters(player).Count > 0)
                additions.Add(Attachment("chapters", "章节", "txt", title + ".章节"));
            return new ChildPage(additions);
        };
        return node;
    }

    /// <summary>
    /// 获取当前身份下的播放器快照。字幕地址只在本次查询和执行使用，章节数据可按当前轨道写入成品。
    /// </summary>
    internal Task<JsonObject> Player(Part p, CancellationToken ct) =>
        api.Signed("/x/player/wbi/v2", $"aid={p.Aid}&cid={p.Cid}"
            + (p.Course ? $"&ep_id={p.Ep}&season_id={p.Season}" : ""), ct);

    /// <summary>用语言和服务端轨道标识区分同语言的字幕，地址刷新不会改变这个引用。</summary>
    internal static string SubtitleKey(JsonObject track) =>
        track.S("lan") + (track.S("id_str") is { Length: > 0 } id ? "." + id : "");

    /// <summary>从当前播放器快照取出有地址的轨道，并移除重复轨道。</summary>
    internal static List<JsonObject> Subtitles(JsonObject data) =>
        data["subtitle"]
            .Rows("subtitles")
            .Where(n => n.S("lan").Length > 0 && n.S("subtitle_url").Length > 0)
            .DistinctBy(SubtitleKey)
            .ToList();
}
