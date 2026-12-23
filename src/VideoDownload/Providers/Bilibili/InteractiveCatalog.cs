namespace VideoDownload.Providers.Bilibili;

public sealed partial class BiliCatalog
{
    private const int MaxInteractiveDepth = 20;

    private async Task<Catalog> Interactive(JsonObject data, string? page, CancellationToken ct)
    {
        var aid = data.N("aid");
        var initial = data.N("cid");
        if (initial == 0)
            initial = data.Rows("pages").FirstOrDefault().N("cid");
        if (initial <= 0)
            throw new InvalidOperationException("互动视频没有可定位的起始片段。");
        var version = await GraphVersion(aid, initial, ct);
        var title = data.S("title");
        var bvid = data.S("bvid");
        var start = new Part(aid, initial, 0, initial, 0, Source: BiliSource.Interactive, Context: version.ToString());
        var root = new Node("interactive", title) { Folder = "interactive" };
        var names = new Dictionary<long, string>();
        var durations = data.Rows("pages").Where(row => row.N("cid") > 0)
            .DistinctBy(row => row.N("cid")).ToDictionary(row => row.N("cid"), row => row.N("duration"));
        var startEdge = await Edge(aid, version, 0, ct);
        var firstPath = Segment(startEdge, initial, title, null);
        var first = PathFiles("interactive-start", "起始片段", [firstPath]);
        root.Children.Add(first);
        Node selected = first;
        if (page != null && page != "1")
        {
            var target = data.Rows("pages").FirstOrDefault(n => n.N("page").ToString() == page);
            if (target.N("cid") <= 0)
                throw new InvalidOperationException("未找到互动投稿中的指定 P。");
            selected = PathFiles("interactive-p" + page, "链接指定 P", [(target.N("cid"), Name(target.S("part"), title))]);
            root.Children.Add(selected);
        }
        AddChoices(root, startEdge, [firstPath], [], new InteractiveRules().Advance(startEdge));
        var source = "https://www.bilibili.com/video/" + bvid + (page == null ? "" : "?p=" + page);
        return new("bili", title, source, Image(data.S("pic")), root, selected.Id, [selected.Id],
            [new("起始片段", first.Id)], [new("interactive", "新建互动视频文件夹")]);

        (long Cid, string Title) Segment(JsonObject edge, long cid, string fallback, string? choice)
        {
            if (!names.TryGetValue(cid, out var name))
            {
                name = Name(edge.S("title"), choice ?? fallback);
                names.Add(cid, name);
            }
            return (cid, name);
        }

        Node PathFiles(string id, string label, (long Cid, string Title)[] path)
        {
            var node = new Node(id, label) { Label = path.Length > 1 ? "路径" : "片段" };
            for (var i = 0; i < path.Length; i++)
            {
                var item = path[i];
                node.Children.Add(Item(start with { Cid = item.Cid, Seconds = durations.GetValueOrDefault(item.Cid) },
                    item.Title, "片段", null, data.S("pic"), description: data.S("desc"),
                    identity: id + ".part-" + i));
            }
            if (path.Length > 1)
            {
                var part = start with { Kind = "interactive-path", Language = string.Join(",", path.Select(n => n.Cid)) };
                var file = new Resource("bili", part.Key, "路径顺序", "json", "", "", "interactive-path", Default: false)
                    { Previewable = true };
                node.Children.Add(new(id + ".order", "分支顺序 " + string.Join("-", id.Split('.').Skip(1)))
                    { File = file });
            }
            return node;
        }

        void AddChoices(Node parent, JsonObject edge, (long Cid, string Title)[] path, long[] visited,
            InteractiveRules rules)
        {
            var choices = edge["edges"].Rows("questions").SelectMany(question => question.Rows("choices"));
            foreach (var choice in choices.DistinctBy(row => row.N("id")))
            {
                var next = choice.N("id");
                var cid = choice.N("cid");
                if (next <= 0 || cid <= 0 || choice.Flag("is_hidden"))
                    continue;
                var label = Name(choice.S("option"), "继续");
                var id = parent.Id + "." + next;
                var branch = new Node(id, label) { LoaderSite = "bili", LoadOnlyOnDemand = true };
                parent.Children.Add(branch);
                if (choice.Flag("locked") || !rules.Allows(choice.S("condition")))
                    branch.Note = "此分支需要满足播放器内的条件";
                else if (visited.Contains(next))
                    branch.Note = "循环回到此路径已访问的片段，可下载上一级路径";
                else if (visited.Length >= MaxInteractiveDepth)
                    branch.Note = "已达到分支展开深度，可下载上一级路径";
                else
                    branch.LoadPage = async token =>
                    {
                        var detail = await Edge(aid, version, next, token);
                        var current = Segment(detail, cid, title, label);
                        var route = path.Append(current).ToArray();
                        var children = new Node(id + ".options", "后续选项");
                        AddChoices(children, detail, route, [.. visited, next],
                            rules.Advance(null, choice.S("native_action")).Advance(detail));
                        var files = PathFiles(id + ".path", "下载此路径的片段", route);
                        return new(children.Children.Count == 0 ? [files] : [files, children]);
                    };
            }
        }
    }

    private async Task<long> GraphVersion(long aid, long initial, CancellationToken ct)
    {
        var player = await api.Signed("/x/player/wbi/v2", $"aid={aid}&cid={initial}", ct);
        var version = player["interaction"].N("graph_version");
        return version > 0 ? version : throw new InvalidOperationException("站点未提供当前互动分支。");
    }

    private Task<JsonObject> Edge(long aid, long version, long edge, CancellationToken ct) =>
        api.Signed("/x/stein/edgeinfo_v2", $"aid={aid}&graph_version={version}&edge_id={edge}", ct);

    internal async Task ValidateGraph(Part p, CancellationToken ct)
    {
        if (!long.TryParse(p.Context, out var saved) || saved != await GraphVersion(p.Aid, p.Season, ct))
            throw new InvalidOperationException("互动分支图已更新，请重新解析来源并确认要下载的路径。");
    }
}
