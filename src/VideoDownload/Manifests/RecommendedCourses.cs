namespace VideoDownload.Manifests;

// 目录只发现清单。下载、历史、分享和自动更新均绑定到每一行自己的发布地址。
public interface IRecommendationDirectory
{
    string Key { get; }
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
            if (subscriptions.Find(item.Address!) is not { } entry || entry.Document.Id != item.Id) continue;
            var state = subscriptions.For(entry);
            state.Catalog.FromDirectory(item, next.Checked);
            state.Error = null;
        }
    }

    public IEnumerable<CourseRow> Rows()
    {
        if (Index == null) yield break;
        foreach (var item in Index.Items)
        {
            var entry = subscriptions.Find(item.Address!);
            if (entry == null)
            {
                yield return new(subscriptions.Open(item.Address!), item);
                continue;
            }
            // 同一路径若改成另一份清单，不能把它关联到原订阅。
            if (entry.Document.Id != item.Id) continue;
            var catalog = subscriptions.For(entry).Catalog;
            catalog.FromDirectory(item, Index.Checked);
            var current = catalog.Index!.Items.Single();
            yield return new(catalog, item with { Version = current.Version });
        }
    }
}
