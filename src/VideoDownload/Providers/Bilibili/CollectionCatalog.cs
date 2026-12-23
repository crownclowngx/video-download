namespace VideoDownload.Providers.Bilibili;

public sealed partial class BiliCatalog
{
    // 解析标题时已经取到首页。首次仍经 Expand 发布，后续换号从独立的新游标重新读取。
    private static async Task PublishFirst(Node root, ChildPage first, PageLoader restart, CancellationToken ct)
    {
        ChildPage? initial = first;
        root.LoadPage = token =>
        {
            if (initial == null)
                return restart(token);
            var page = initial;
            initial = null;
            return Task.FromResult(page);
        };
        await root.Expand(ct);
    }

    /// <summary>
    /// 先用目录响应生成作品行。展开时再读取作品详情，以完整的分 P 列表生成文件和附件节点。
    /// 作品的稳定编号同时用于跨页去重和保留用户勾选。
    /// </summary>
    private Node CollectionVideo(long aid, string title) =>
        new("v" + aid, title)
        {
            Folder = "work",
            LoaderSite = "bili",
            LoadPage = async token => new ChildPage(Pages(await View("aid=" + aid, token))),
        };

    /// <summary>
    /// 打开一个独立合集或系列并加载首批作品。返回的资源树默认选择整个目录，
    /// 后续页通过 ChildPage.Next 按需读取，提交时也沿同一游标补齐用户选中的范围。
    /// </summary>
    private async Task<Catalog> Collection(long mid, long id, bool series, CancellationToken ct)
    {
        const int pageSize = 20;
        JsonObject? metadata = null;
        var source = $"https://space.bilibili.com/{mid}/lists/{id}?type={(series ? "series" : "season")}";
        var reference = new Uri(source);
        async Task<ChildPage> Read(int page, System.Collections.Immutable.ImmutableHashSet<long> preceding, CancellationToken token)
        {
            var result = await api.CatalogData(
                series ? $"/x/series/archives?mid={mid}&series_id={id}&pn={page}&ps={pageSize}"
                    : $"/x/polymer/web-space/seasons_archives_list?mid={mid}&season_id={id}&page_num={page}&page_size={pageSize}",
                token, reference);
            var rows = result.Rows("archives").ToArray();
            var pagination = result["page"];
            var actual = pagination.N(series ? "num" : "page_num");
            var size = pagination.N(series ? "size" : "page_size");
            var total = pagination.N("total");
            if (actual > 0 && actual != page || rows.Length == 0 && (page - 1) * pageSize < total)
                throw new InvalidDataException("站点返回的目录分页不完整，请重试。");
            var next = rows.Length > 0 && total > page * (size > 0 ? size : pageSize);
            token.ThrowIfCancellationRequested();
            metadata ??= result["meta"] as JsonObject;
            // 返回的下一页持有新集合。若调用方取消并丢弃本页，重试仍从原集合开始去重。
            var seen = preceding.ToBuilder();
            return new(
                rows.Where(v => v.N("aid") > 0 && seen.Add(v.N("aid")))
                    .Select(v => CollectionVideo(v.N("aid"), v.S("title"))).ToList(),
                next ? t => Read(page + 1, seen.ToImmutable(), t) : null);
        }
        var first = await Read(1, [], ct);
        if (first.Items.Count == 0)
            throw new InvalidOperationException("合集或系列为空、已失效或当前账号不可访问。");
        var title = metadata.S("name") is { Length: > 0 } name ? name : series ? "视频系列" : "视频合集";
        var root = new Node("root", title) { Folder = "root", LoaderSite = "bili" };
        await PublishFirst(root, first, token => Read(1, [], token), ct);
        return new("bili", title, source, Image(metadata.S("cover")), root, root.Id, [root.Id], [],
            [new("root", series ? "新建系列文件夹" : "新建合集文件夹"), new("work", "按视频分文件夹")]);
    }
}
