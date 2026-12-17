namespace VideoDownload.Providers.Bilibili;

public sealed partial class BiliCatalog
{
    internal static readonly OutputProfile ReplayProfile = VideoProfile with
    {
        Id = "replay",
        Media = VideoProfile.Media! with { ChapterModes = null },
    };
    private const string ReplayCenter = "https://link.bilibili.com/p/center/index#/user-center/my-record";
    private const string LiveApi = "https://api.live.bilibili.com";

    private async Task<Catalog> ReplayCatalog(string kind, string reference, CancellationToken ct)
    {
        if (kind == "room")
        {
            var page = new Uri("https://live.bilibili.com/" + reference);
            var status = await api.Get("/xlive/web-room/v1/index/getInfoByRoom?room_id=" + reference, ct,
                page, LiveApi);
            throw new InvalidOperationException(status["room_info"].N("live_status") == 1
                ? "直播仍在进行，请在回放生成后使用点播链接。"
                : "房间页没有可定位的回放，请使用具体回放链接。");
        }
        if (kind == "record")
        {
            var part = new Part(0, 0, 0, 0, 0, Source: BiliSource.Replay, Context: reference);
            var data = await ReplayInfo(part, ct);
            var title = Name(data.S("title"), "直播回放");
            var root = ReplayItem(part with { Seconds = data.N("duration") }, title, "record-" + reference, data.S("cover"));
            return new("bili", title, "https://live.bilibili.com/record/" + reference, Image(data.S("cover")),
                root, root.Id, [root.Id], [], []);
        }
        if (kind == "slice")
        {
            var session = Slice.Read(reference);
            var root = new Node("live-replay", "直播回放片段")
            {
                Folder = "replay", LoaderSite = "bili", RefreshOnIdentityChange = true,
                LoadPage = async token => new(await ReplaySlices(session, "", token)),
            };
            await root.Expand(ct);
            return new("bili", root.Title, session.Page.AbsoluteUri, null, root, root.Id, [root.Id], [],
                [new("replay", "新建回放文件夹")]);
        }

        var result = new Node("replays", "我的直播回放")
        {
            LoaderSite = "bili", RefreshOnIdentityChange = true,
            LoadPage = token => Page(1, [], token),
        };
        async Task<ChildPage> Page(int page, HashSet<long> seen, CancellationToken token)
        {
            const int size = 20;
            var data = await api.Get($"/xlive/app-blink/v1/anchorVideo/AnchorGetReplayList?page={page}&page_size={size}",
                token, new(ReplayCenter), LiveApi, requireAccount: true);
            List<Node> nodes = [];
            foreach (var row in data.Rows("replay_info"))
            {
                if (row.N("replay_id") <= 0 || !seen.Add(row.N("replay_id")))
                    continue;
                var key = row.N("live_key");
                var start = row.N("start_time");
                var end = row.N("end_time");
                var info = row["live_info"];
                var title = Name(info.S("title"), "直播回放");
                var node = new Node("replay-" + row.N("replay_id"), title)
                {
                    Folder = "replay", LoaderSite = "bili", RefreshOnIdentityChange = true,
                    Note = end <= start ? "直播尚未结束或回放尚未生成" : null,
                };
                if (key > 0 && start > 0 && end > start)
                {
                    var session = new Slice(key, start, end, 0);
                    node.LoadPage = async inner => new(await ReplaySlices(session, info.S("cover"), inner));
                }
                nodes.Add(node);
            }
            if (nodes.Count == 0 && page == 1)
                return new([new("empty", "当前账号暂无可见的直播回放场次")]);
            return new(nodes, nodes.Count > 0 && data["pagination"].N("total") > (long)page * size
                ? next => Page(page + 1, seen, next) : null);
        }
        await result.Expand(ct);
        return new("bili", result.Title, ReplayCenter, null, result, result.Id, [], [],
            [new("replay", "按场次建文件夹")]);
    }

    private async Task<List<Node>> ReplaySlices(Slice session, string cover, CancellationToken ct)
    {
        var data = await SliceResponse(session, ct);
        var nodes = new List<Node>();
        foreach (var row in data.Rows("list").OrderBy(r => r.N("start_time")))
        {
            var start = row.N("start_time");
            var end = row.N("end_time");
            if (start < session.Start || end > session.End || end <= start)
                continue;
            var id = $"{session.Key}-{start}-{end}";
            if (nodes.Any(n => n.Id == id))
                continue;
            var title = "回放 " + TimeSpan.FromSeconds(start - session.Start).ToString(@"hh\-mm\-ss");
            var part = new Part(session.Key, start, end, 0, end - start,
                Source: BiliSource.ReplaySlice, Context: session.KeyText);
            nodes.Add(!SliceAllowed(data, row)
                ? new Node(id, title) { Note = "当前时段不可点播或站点尚未返回媒体" }
                : ReplayItem(part, title, id, cover));
        }
        if (nodes.Count == 0)
            throw new InvalidOperationException("当前场次暂无可点播的回放片段，可能尚未生成或已过期。");
        return nodes;
    }

    private static bool SliceAllowed(JsonObject data, JsonObject row) =>
        row.S("stream").Length > 0 && !data.Rows("ban_list").Any(ban =>
            ban.N("start_time") < row.N("end_time") && ban.N("end_time") > row.N("start_time"));

    private Task<JsonObject> SliceResponse(Slice session, CancellationToken ct)
    {
        var endpoint = session.Anchor > 0 ? "/xlive/web-room/v1/videoService/GetUserSliceStream"
            : "/xlive/app-blink/v1/anchorVideo/GetSliceStream";
        return api.Get(endpoint + "?" + session.Query + (session.Anchor > 0 ? $"&live_uid={session.Anchor}" : ""),
            ct, session.Page, LiveApi, requireAccount: true);
    }

    private static Node ReplayItem(Part part, string title, string id, string cover)
    {
        var node = new Node(id, title) { Label = "回放" };
        var media = new Resource("bili", part.Key, "回放视频", "mp4", id, "段", "replay", true)
            { Profile = ReplayProfile };
        node.Children.Add(new(id + ".media", title) { File = media });
        AddDetails(node, part, media, title, cover, "", "回放信息");
        return node;
    }

    internal async Task<JsonObject> ReplayInfo(Part part, CancellationToken ct)
    {
        if (part.Source == BiliSource.ReplaySlice)
        {
            var data = await SliceResponse(Slice.Read(part.Context), ct);
            var row = data.Rows("list").FirstOrDefault(item => item.N("start_time") == part.Cid
                && item.N("end_time") == part.Ep);
            if (row == null || !SliceAllowed(data, row))
                throw new InvalidOperationException("该回放片段已变化或当前身份无法访问，请重新解析回放。");
            return row;
        }
        var target = Uri.EscapeDataString(part.Context);
        return await api.Get("/xlive/web-room/v1/record/getInfoByLiveRecord?rid=" + target, ct,
            new("https://live.bilibili.com/record/" + target), LiveApi);
    }

    private record Slice(long Key, long Start, long End, long Anchor)
    {
        public string KeyText => $"{Key}~{Start}~{End}~{Anchor}";
        public string Query => $"live_key={Key}&start_time={Start}&end_time={End}";
        public Uri Page => new("https://live.bilibili.com/web-cut/quick-publish.html?" + Query
            + (Anchor > 0 ? "&anchor_id=" + Anchor : ""));

        public static Slice Read(string text)
        {
            var value = text.Split('~').Select(long.Parse).ToArray();
            return new(value[0], value[1], value[2], value[3]);
        }
    }
}
