namespace VideoDownload.Providers.Bilibili;

public sealed partial class BiliCatalog
{
    private Task<Catalog> ResolveExtra(string kind, string id, CancellationToken ct)
    {
        if (kind is "course-ep" or "course-ss" or "au" or "am"
            && (!long.TryParse(id, out var value) || value <= 0))
            throw new InvalidOperationException("资源编号无效。");
        return kind switch
        {
            "course-ep" or "course-ss" => CourseCatalog(long.Parse(id), kind == "course-ep", ct),
            "au" or "am" => MusicCatalog(long.Parse(id), kind == "am", ct),
            "record" or "slice" or "my-records" or "room" => ReplayCatalog(kind, id, ct),
            _ => throw new InvalidOperationException("当前入口不受支持。"),
        };
    }

    internal static Uri CoursePage(long id, bool episode = true) =>
        new("https://www.bilibili.com/cheese/play/" + (episode ? "ep" : "ss") + id);

    internal async Task<JsonObject> CourseInfo(long id, bool episode, CancellationToken ct)
    {
        var query = "?" + (episode ? "ep_id=" : "season_id=") + id;
        try
        {
            return await api.Get("/pugv/view/web/season/v2" + query, ct, CoursePage(id, episode));
        }
        catch (ContentMissing)
        {
            return await api.Get("/pugv/view/web/season" + query, ct, CoursePage(id, episode));
        }
    }

    internal static IEnumerable<JsonObject> Lessons(JsonObject data) => data.Rows("episodes")
        .Concat(data.Rows("sections").SelectMany(section => section.Rows("episodes")));

    internal static bool PreviewLesson(JsonObject row) => row.Flag("is_preview") || row.Flag("is_preview_video")
        || row.Flag("is_trial") || row.N("preview_duration") > 0;

    private async Task<Catalog> CourseCatalog(long id, bool episode, CancellationToken ct)
    {
        var data = await CourseInfo(id, episode, ct);
        var season = data.N("season_id");
        if (season <= 0)
            throw new InvalidOperationException("站点未返回课程编号。");
        var title = Name(data.S("title"), "课程");
        var root = new Node("course-" + season, title) { Folder = "course" };
        string? focus = null;
        Node? AddLesson(JsonObject row, HashSet<long> lessons)
        {
            var eid = row.N("id");
            if (eid <= 0 || !lessons.Add(eid))
                return null;
            var name = Name(row.S("title"), "课时 " + eid);
            var preview = PreviewLesson(row);
            var seconds = preview ? row.N("preview_duration") : row.N("duration");
            var part = new Part(row.N("aid"), row.N("cid"), eid, season, seconds,
                Source: preview ? BiliSource.CoursePreview : BiliSource.Course);
            var index = row.N("index");
            var note = row.N("ep_status") == -1 ? "课时尚未发布" : preview ? "仅试看"
                : row["playable"] != null && !row.Flag("playable") || row.N("status") == 2
                    ? "当前身份暂不可播放，提交前将复查" : null;
            var node = row.N("ep_status") == -1
                ? new Node("course-lesson-" + eid, name)
                : Item(part, name + (preview ? "（试看）" : ""), "课时", index > 0 ? index.ToString("D2") : null,
                    Name(row.S("cover"), data.S("cover")), description: data.S("subtitle"),
                    identity: "course-lesson-" + eid);
            node.Note = note ?? node.Note;
            if (episode && eid == id && focus == null)
                focus = node.Id;
            return node;
        }
        ChildPage Start(JsonObject info)
        {
            var lessons = new HashSet<long>();
            List<Node> items = [];
            foreach (var section in info.Rows("sections"))
            {
                var group = new Node(root.Id + "-section-" + items.Count, Name(section.S("title"), "章节"));
                group.Children.AddRange(section.Rows("episodes").Select(r => AddLesson(r, lessons)).OfType<Node>());
                if (group.Children.Count > 0)
                    items.Add(group);
            }
            items.AddRange(info.Rows("episodes").Select(r => AddLesson(r, lessons)).OfType<Node>());
            var more = info["episode_page"].N("total") > lessons.Count || info["episode_page"].Flag("next");
            return new(items, more ? token => Page(1, lessons, token) : null);
        }
        async Task<ChildPage> Page(int page, HashSet<long> previous, CancellationToken token)
        {
            var result = await api.Get($"/pugv/view/web/ep/list?season_id={season}&ps=50&pn={page}",
                token, CoursePage(season, false));
            var rows = result.Rows("items").ToList();
            var seen = new HashSet<long>(previous);
            return new(rows.Select(r => AddLesson(r, seen)).OfType<Node>().ToList(),
                rows.Count > 0 && result["page"].Flag("next") ? next => Page(page + 1, seen, next) : null);
        }
        await PublishFirst(root, Start(data), async token => Start(await CourseInfo(id, episode, token)), ct);
        while (episode && focus == null && root.HasMore)
            await root.Expand(ct);
        if (episode && focus == null || root.Children.Count == 0 && !root.HasMore)
            throw new InvalidOperationException("未找到可定位的课程课时。");
        return new("bili", title, CoursePage(id, episode).AbsoluteUri, Image(data.S("cover")), root, focus,
            [focus ?? root.Id], focus == null ? [] : [new("当前课时", focus), new("整门课程", root.Id)],
            [new("course", "新建课程文件夹")]);
    }

    private static string Name(string value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;
}
