using System.Web;
using VideoDownload.Infrastructure.Extraction;

namespace VideoDownload.Providers.YouTube;

public sealed partial class YouTubeSite
{
    internal static readonly ExtractionScope ListScope = new("YoutubeTab", [
        "https://www.youtube.com/playlist", "https://www.youtube.com/youtubei/",
        "https://www.youtube.com/s/player/", "https://www.youtube.com/iframe_api"
    ]) { UseLocalSystemProxy = true };

    private sealed record ListEntry(string Key, string? Current, int? Position)
    {
        public string Page => "https://www.youtube.com/playlist?list=" + Key;
        public string Source => Current == null ? Page : Watch(Current) + "&list=" + Key
            + (Position == null ? "" : "&index=" + Position);

        public static ListEntry? Parse(string input)
        {
            if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || input.Length > 4096
                || input.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || input.Contains('\\')
                || uri.Scheme is not ("http" or "https") || !uri.IsDefaultPort || uri.UserInfo != "")
                return null;
            var query = HttpUtility.ParseQueryString(uri.Query);
            // 动态电台及用户专属的短代号不能作为可稳定重开的列表键。
            if (query["list"] is not { Length: >= 3 and <= 100 } key
                || !(key.StartsWith("PL", StringComparison.Ordinal) || key.StartsWith("UU", StringComparison.Ordinal))
                || !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                return null;
            if (uri.IdnHost is "youtube.com" or "www.youtube.com" or "m.youtube.com"
                && uri.AbsolutePath == "/playlist")
                return new(key, null, null);
            var current = YouTubeSite.Parse(input);
            if (current == null) return null;
            int? index = query["index"] is not { } raw ? null :
                raw.All(char.IsAsciiDigit) && int.TryParse(raw, out var n) && n is > 0 and <= 10000 ? n : -1;
            return new(key, current, index);
        }
    }

    // 上游按偏移重扫。续页重读一个边界条目，拒绝跨页漂移。每次调用复制计数，取消不污染重试。
    private async Task<Catalog> Playlist(ListEntry list, CancellationToken ct)
    {
        if (list.Position == -1) throw new InvalidDataException("列表位置无效。");
        var page = new Uri(list.Page);
        // 每次最多读取 100 行。给续页的重叠校验预留一行，常见列表只启动一次解析。
        const int size = 99;
        Task<MediaPage> Fetch(int start, int count, CancellationToken token)
        {
            Task<MediaPage> Guest() => extractor.Page(ListScope, page, start, count, token);
            return account == null ? Guest()
                : account.Request(LoginOperation.Playlist, Guest, s => s.Page(page, start, count, token), token);
        }

        // 首页提供目录名。仅首次展开复用本次响应，身份变化后从头请求。
        MediaPage? first = await Fetch(0, size, ct);
        var title = string.IsNullOrWhiteSpace(first.Title) ? list.Key : first.Title.Trim();
        PageLoader Load(int offset, string? prior, Dictionary<string, int> occurrences) => async token =>
        {
            if (offset >= 10000)
                throw new InvalidDataException("已到列表读取上限，请缩小范围。");
            var overlap = offset == 0 ? 0 : 1;
            var start = offset - overlap;
            int count = Math.Min(size, 10000 - offset) + overlap;
            var rows = first ?? await Fetch(start, count, token);
            first = null;
            token.ThrowIfCancellationRequested();
            if (rows.Items.Length <= overlap || rows.Items.Length > count
                || prior != null && rows.Items[0].Id != prior
                || rows.Next is { } next && next != start + rows.Items.Length)
                throw new InvalidDataException("播放列表为空或顺序已变化，请重新打开。");

            var counts = new Dictionary<string, int>(occurrences);
            var nodes = new List<Node>();
            var position = offset;
            foreach (var item in rows.Items.Skip(overlap))
            {
                if (!ValidId(item.Id))
                    throw new InvalidDataException("列表有无法定位的条目，请重新核对。");
                // 隐藏无标题占位项，仍按上游位置计算序号、重复次数和翻页边界。
                position++;
                int occurrence = counts[item.Id] = counts.GetValueOrDefault(item.Id) + 1;
                if (string.IsNullOrWhiteSpace(item.Title)) continue;
                nodes.Add(new($"entry:{item.Id}:{occurrence}", item.Title)
                {
                    File = ListedVideo(item.Id),
                    Number = position.ToString("D3")
                });
            }
            return new(nodes, rows.Next == null ? null : Load(rows.Next.Value, rows.Items[^1].Id, counts));
        };

        var root = new Node("playlist:" + list.Key, title)
        {
            Folder = "playlist", RefreshOnIdentityChange = true, LoaderSite = Id, LoadPage = Load(0, null, [])
        };
        Node? current = null;
        do
        {
            await root.Expand(ct);
            if (list.Current == null)
            {
                if (root.Children.Count > 0) break;
                if (!root.HasMore) throw new InvalidDataException("播放列表中没有可显示的视频。");
                continue;
            }
            var target = Video(list.Current).Reference;
            current = list.Position is { } index ? root.Children.FirstOrDefault(n => n.Number == index.ToString("D3"))
                : root.Children.FirstOrDefault(n => n.File!.Reference == target);
            if (current != null && current.File!.Reference != target)
                throw new InvalidDataException("列表位置与指定视频不符，请重新确认。");
        } while (current == null && root.HasMore);
        if (list.Current != null && current == null)
            throw new InvalidDataException("播放列表中没有找到指定视频，未自动选择其他内容。");
        var all = new Scope("整个列表", root.Id);
        var focus = current?.Id ?? root.Id;
        return new(Id, title, list.Source, null, root, focus, [focus],
            current == null ? [all] : [new("当前视频", focus), all], [new("playlist", "按播放列表建目录")]);
    }
}
