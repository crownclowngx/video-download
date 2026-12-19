namespace VideoDownload.Core;

/// <summary>收藏沿用入口匹配规则。保存失败时撤销本次修改，不修改任务和已下载文件。</summary>
public sealed class BookmarkLibrary
{
    private readonly List<Bookmark> items;
    private readonly Func<bool> save;
    public IReadOnlyList<Bookmark> Items { get; }

    internal BookmarkLibrary(List<Bookmark> items, Func<bool> save)
    {
        this.items = items;
        this.save = save;
        Items = items.AsReadOnly();
    }

    public bool Contains(CatalogKey key, Sites sites) => items.Any(b => b.Matches(key, sites));

    public bool Set(Catalog catalog, Sites sites, bool saved)
    {
        if (!saved) return RemoveWhere(b => b.Matches(catalog.Key, sites));
        if (Contains(catalog.Key, sites)) return true;
        items.Add(new(catalog.Title, catalog.Source, catalog.Cover, catalog.Site));
        if (save()) return true;
        items.RemoveAt(items.Count - 1);
        return false;
    }

    public bool Remove(Bookmark item) => RemoveWhere(b => b == item);

    private bool RemoveWhere(Predicate<Bookmark> match)
    {
        var before = items.ToArray();
        if (items.RemoveAll(match) == 0 || save()) return true;
        items.Clear();
        items.AddRange(before);
        return false;
    }
}
