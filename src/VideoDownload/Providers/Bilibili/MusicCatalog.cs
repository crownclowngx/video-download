namespace VideoDownload.Providers.Bilibili;

public sealed partial class BiliCatalog
{
    internal static readonly OutputProfile MusicProfile = new("music",
        Media: new(Modes: [MediaMode.Audio],
            AudioFiles: [new("", "自动", "m4a"), new("AAC", "AAC", "m4a"), new("MP3", "MP3", "mp3"),
                new("FLAC", "FLAC", "flac")]));

    internal static Uri MusicPage(long id, bool menu = false) =>
        new("https://www.bilibili.com/audio/" + (menu ? "am" : "au") + id);

    internal Task<JsonObject> MusicInfo(long id, CancellationToken ct) =>
        MusicApi("song/info", $"sid={id}", MusicPage(id), ct);

    internal Task<JsonObject> MusicApi(string path, string query, Uri page, CancellationToken ct) =>
        api.Get("/audio/music-service-c/web/" + path + "?" + query, ct, page, "https://www.bilibili.com");

    private async Task<Catalog> MusicCatalog(long id, bool menu, CancellationToken ct)
    {
        var source = MusicPage(id, menu);
        JsonObject data;
        if (!menu)
            data = await MusicInfo(id, ct);
        else
        {
            try
            {
                data = await MusicApi("menu/info", $"sid={id}", source, ct);
            }
            catch (Exception e) when (e is ContentMissing or JsonException)
            {
                // 有些列表仍能按页读取，但已没有独立的歌单详情页。
                data = new();
            }
        }
        var title = Name(data.S("title"), menu ? "歌单 " + id : "音频 " + id);
        var root = menu ? new Node("menu-" + id, title) { Folder = "menu" } : MusicTrack(data, id, "song-" + id);
        if (menu)
        {
            const int pageSize = 20;
            var seen = new HashSet<long>();
            var occurrences = new Dictionary<long, int>();
            List<JsonObject>? snapshot = null;
            async Task<ChildPage> Page(int page, CancellationToken token)
            {
                List<JsonObject> tracks;
                bool more;
                if (snapshot == null)
                {
                    try
                    {
                        var result = await MusicApi("song/of-menu", $"sid={id}&pn={page}&ps={pageSize}", source, token);
                        tracks = result.Rows("data").ToList();
                        var pages = result.N("pageCount");
                        more = pages > 0 ? page < pages : tracks.Count == pageSize;
                    }
                    catch (Exception e) when (e is ContentMissing or JsonException)
                    {
                        // 公开目录可能通过另一接口返回站点当前展示的曲目快照。
                        var result = await api.Get($"/audio/music-service-c/menus/{id}", token, source);
                        snapshot = result.Rows("songsList").ToList();
                        root.Note = $"站点当前提供 {snapshot.Count} 首曲目";
                        (tracks, more) = SliceSnapshot(snapshot, page);
                    }
                }
                else
                    (tracks, more) = SliceSnapshot(snapshot, page);
                var previousPages = seen.ToHashSet();
                List<Node> nodes = [];
                for (var index = 0; index < tracks.Count; index++)
                {
                    var track = tracks[index];
                    var sid = track.N("id") is > 0 and var songId ? songId : track.N("song_id");
                    var number = (page - 1) * pageSize + index + 1;
                    if (sid <= 0)
                    {
                        nodes.Add(new("missing-song-" + number, Name(track.S("title"), "失效曲目"))
                            { Number = number.ToString("D2"), Note = "曲目已失效或当前不可见" });
                        continue;
                    }
                    if (previousPages.Contains(sid))
                        continue;
                    seen.Add(sid);
                    var occurrence = occurrences.GetValueOrDefault(sid) + 1;
                    occurrences[sid] = occurrence;
                    nodes.Add(MusicTrack(track, sid, $"song-{sid}-{occurrence}", number.ToString("D2"), true));
                }
                return new(nodes, more && tracks.Count > 0 && (snapshot != null || nodes.Count > 0)
                    ? next => Page(page + 1, next) : null);
            }
            static (List<JsonObject> Tracks, bool More) SliceSnapshot(List<JsonObject> rows, int page) =>
                (rows.Skip((page - 1) * pageSize).Take(pageSize).ToList(), rows.Count > page * pageSize);
            root.LoadPage = token => Page(1, token);
            await root.Expand(ct);
            if (root.Children.Count == 0 && !root.HasMore && data.Count == 0)
                throw new ContentMissing();
            if (Image(data.S("cover")) is { } cover && ImageExtension(cover) is { } suffix)
            {
                var part = new Part(id, 0, 0, 0, 0, "cover", cover, BiliSource.Music, "menu");
                var file = new Resource("bili", part.Key, "封面", suffix, "", "", "cover", Default: false)
                    { Previewable = true };
                root.Children.Insert(0, new(root.Id + ".cover", title) { File = file });
            }
        }
        return new("bili", title, source.AbsoluteUri, Image(data.S("cover")), root, root.Id, [root.Id], [],
            menu ? [new("menu", "新建歌单文件夹")] : []);
    }

    private Node MusicTrack(JsonObject data, long id, string nodeId, string? number = null, bool deferred = false)
    {
        var title = Name(data.S("title"), "音频 " + id);
        var part = new Part(id, 0, 0, 0, data.N("duration"), Source: BiliSource.Music);
        var removed = data.Flag("is_delete") || data.Flag("is_del") || data.Flag("is_off");
        var node = new Node(nodeId, title)
        {
            Number = number,
            Note = removed ? "曲目已下架" : data.Flag("is_locked") ? "当前曲目可能需要授权" : null,
            LoaderSite = "bili",
            RefreshOnIdentityChange = true,
            OptionalTypes = [new(new("bili", "lyrics"), "歌词", false)],
        };
        if (removed)
            return node;
        var file = new Resource("bili", part.Key, "音频", "m4a", "au" + id, "首", "music", Media: true)
            { Profile = MusicProfile };
        node.Children.Add(new(nodeId + ".media", title) { File = file });
        AddDetails(node, part, file, title, Name(data.S("cover"), data.S("cover_url")), data.S("intro"), "音频信息");
        Node Lyrics() => AttachmentNode(node, part, file, "lyrics", "歌词", "lrc", title);
        if (data.S("lyric").Length > 0 || data.S("lyric_url").Length > 0)
            node.Children.Add(Lyrics());
        else if (deferred)
            node.LoadPage = async ct => new((await MusicInfo(id, ct)).S("lyric").Length > 0 ? [Lyrics()] : []);
        return node;
    }

    private static string? ImageExtension(string path)
    {
        var suffix = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return suffix is "jpg" or "jpeg" or "png" or "webp" or "avif" ? suffix : null;
    }

    private static Node AttachmentNode(Node node, Part part, Resource media, string kind, string label,
        string extension, string title, string reference = "") =>
        new(node.Id + "." + kind, title)
        {
            File = media with
            {
                Key = (part with { Kind = kind, Language = reference }).Key,
                Type = label, TypeId = kind, Extension = extension, Media = false,
                Default = false, Profile = null, Previewable = true,
            },
        };

    private static void AddDetails(Node node, Part part, Resource media, string title, string cover,
        string description, string metadataLabel)
    {
        if (Image(cover) is { } image && ImageExtension(image) is { } suffix)
            node.Children.Add(AttachmentNode(node, part, media, "cover", "封面", suffix, title, image));
        if (description.Length > 0)
            node.Children.Add(AttachmentNode(node, part, media, "description", "简介", "txt", title + ".简介"));
        node.Children.Add(AttachmentNode(node, part, media, "metadata", metadataLabel, "json", title + "." + metadataLabel));
    }
}
