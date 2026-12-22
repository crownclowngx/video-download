namespace VideoDownload.Manifests;

// 目录只发现清单。下载、历史、分享和自动更新均绑定到每一行自己的发布地址。
public interface IRecommendationDirectory
{
    string Key { get; }
    IPublicationSource Open(string address);
    Task<PublicationIndex> Check(PublicationIndex? cached, CancellationToken ct);
}

public sealed record CourseRow(Recommendations Catalog, Recommendation Item)
{
    public ShelfEntry? Entry => Catalog.Find(Item.Id);
    public bool Changed => Catalog.Changed(Item);
    public bool Matches(string query) =>
        $"{Item.Title} {Item.Publisher} {Item.Summary} {Item.Id} {Catalog.Address}"
            .Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Item.Tags?.Any(tag => tag.Contains(query, StringComparison.OrdinalIgnoreCase)) == true;
}

public sealed class RecommendedCourses(IRecommendationDirectory directory, IPublicationStore store,
    Subscriptions subscriptions)
{
    public PublicationIndex? Index { get; private set; }
    public void Load() => Index = Validate(store.Load(directory.Key));

    private static PublicationIndex? Validate(PublicationIndex? index)
    {
        if (index != null && (index.Items.Any(i => !ManifestFormat.ValidUrl(i.Address)) ||
            index.Items.Select(i => i.Address).Distinct().Count() != index.Items.Length))
            throw new InvalidDataException("推荐目录中的发布地址无效或重复。");
        return index;
    }

    public async Task Check(CancellationToken ct)
    {
        var next = Validate(await directory.Check(Index, ct))!;
        ct.ThrowIfCancellationRequested();
        store.Save(directory.Key, next);
        Index = next;
        foreach (var item in next.Items)
        {
            if (subscriptions.Find(item.Address!) is not { Installed.Recommended: true } entry ||
                item.Id.Length != 0 && entry.Document.Id != item.Id) continue;
            var state = subscriptions.For(entry);
            state.Catalog.FromDirectory(Describe(item, entry), next.Checked);
            state.Error = null;
        }
    }

    // 目录可能仅知道文件位置。已安装的文件始终用原清单编号校验，不能因路径复用而换成另一份清单。
    private static Recommendation Describe(Recommendation item, ShelfEntry entry)
    {
        if (item.Id.Length != 0) return item;
        var saved = entry.Installed!;
        var doc = saved.Original;
        return item with { Id = doc.Id, Title = doc.Title, Publisher = doc.Author ?? item.Publisher,
            Version = saved.Version.ContentId == item.Version.ContentId
                ? item.Version with { Bytes = saved.Version.Bytes, MetadataOnly = false } : item.Version,
            Summary = doc.DescriptionText ?? item.Summary, Tags = doc.Tags?.ToArray() };
    }

    public IEnumerable<CourseRow> Rows()
    {
        if (Index == null) yield break;
        foreach (var item in Index.Items)
        {
            var entry = subscriptions.Find(item.Address!);
            if (entry == null)
            {
                yield return new(subscriptions.OpenRecommended(item.Address!), item);
                continue;
            }
            // 同一路径若改成另一份清单，不能把它关联到原订阅。
            if (item.Id.Length != 0 && entry.Document.Id != item.Id) continue;
            var catalog = subscriptions.For(entry).Catalog;
            var row = Describe(item, entry);
            if (entry.Installed!.Recommended) catalog.FromDirectory(row, Index.Checked);
            var current = catalog.Index!.Items.Single();
            yield return new(catalog, row with { Version = current.Version });
        }
    }
}
