using System.Text.Json;

namespace VideoDownload.Manifests;

public sealed record Edition(string Revision, string ContentId, long Bytes, string Date, string Note,
    string? Validator = null, bool MetadataOnly = false);
public sealed record Recommendation(string Id, string Title, string Publisher, string Summary, Edition Version,
    string? Address = null, string[]? Tags = null);
public sealed record PublicationIndex(string Revision, string? Validator, DateTimeOffset Checked, Recommendation[] Items);
public sealed record RemoteFile(Edition Version, byte[] Bytes);
public sealed record SubscriptionOptions(bool Startup = true, bool Automatic = false, bool FullCheck = false, string? Digest = null);
public interface ISubscriptionResolver
{
    IPublicationSource Open(string address, string? digest = null);
}

public sealed class FullCheckRequired() : IOException("来源不提供轻量版本信息，可选择下载并比较。");

/// <summary>版本标识仅由来源解释。正文只能取自被选中的版本。</summary>
public interface IPublicationSource
{
    string Key { get; }
    bool HasHistory => true;
    Task<PublicationIndex> Check(PublicationIndex? cached, CancellationToken ct);
    Task<Edition[]> History(string id, Edition current, CancellationToken ct);
    Task<Edition> Resolve(string id, Edition version, CancellationToken ct);
    Task<RemoteFile> Fetch(string id, Edition? version, CancellationToken ct);
    Task<bool> IsForward(string id, Edition installed, Edition next, CancellationToken ct);
}

public interface IPublicationStore
{
    PublicationIndex? Load(string source);
    void Save(string source, PublicationIndex index);
    string NewPath();
}

public sealed class Recommendations(IPublicationSource source, IPublicationStore store, ManifestLibrary library,
    bool recommended = false)
{
    private string CacheKey => recommended ? source.Key + "#recommended" : source.Key;
    public string Address => source.Key;
    public bool HasHistory => source.HasHistory;
    public PublicationIndex? Index { get; private set; }
    public void Load() => Index = store.Load(CacheKey);

    internal void FromDirectory(Recommendation item, DateTimeOffset check)
    {
        if (Index != null && (Index.Checked > check ||
            Index.Checked == check && Index.Items is [var current] && current == item)) return;
        Index = new(item.Version.Revision, null, check, [item]);
    }

    public async Task Check(CancellationToken ct)
    {
        var index = await source.Check(Index, ct);
        ct.ThrowIfCancellationRequested();
        if (index.Items.Length == 0) throw new InvalidDataException("发布地址没有可用清单，已保留本地内容。");
        if (index.Items is [var candidate] && candidate.Version.Validator != null &&
            Find(candidate.Id)?.Installed is { } saved && candidate.Version.Validator == saved.Version.Validator &&
            candidate.Version.MetadataOnly)
            index = index with { Items = [candidate with { Version = saved.Version }] };
        store.Save(CacheKey, index);
        Index = index;
    }

    public ShelfEntry? Find(string id) => library.Entries.FirstOrDefault(e =>
        e.Installed?.Source == source.Key && e.Installed.Original.Id == id);

    public bool Changed(Recommendation item) => Find(item.Id)?.Installed is { } saved &&
        saved.Version.ContentId != item.Version.ContentId;

    public Task<Edition[]> History(Recommendation item, CancellationToken ct) =>
        source.History(item.Id, item.Version, ct);

    public Task<bool> Forward(ShelfEntry entry, Recommendation item, CancellationToken ct) =>
        source.IsForward(item.Id, entry.Installed!.Version, item.Version, ct);

    public async Task<InstalledEdition> Preview(CancellationToken ct)
    {
        Edition? version = null;
        if (HasHistory)
        {
            var index = await source.Check(null, ct).ConfigureAwait(false);
            version = index.Items.Single().Version;
        }
        return await Read(null, version, ct).ConfigureAwait(false);
    }

    public async Task<InstalledEdition> Fetch(Recommendation item, Edition version, CancellationToken ct)
    {
        if (version.ContentId.Length == 0) version = await source.Resolve(item.Id, version, ct).ConfigureAwait(false);
        return await Read(recommended && item.Id.Length == 0 ? null : item.Id, version, ct).ConfigureAwait(false);
    }

    private async Task<InstalledEdition> Read(string? id, Edition? expected, CancellationToken ct)
    {
        var (version, bytes) = await source.Fetch(id ?? "", expected, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var doc = ManifestFormat.Parse(bytes);
        if (id != null && doc.Id != id || !doc.CanEdit || bytes.LongLength != version.Bytes)
            throw new InvalidDataException("发布的清单与目录不匹配或含不支持的字段。");
        return new(source.Key, version, doc, ManifestLibrary.Hash(bytes))
        {
            PublishedBytes = recommended ? bytes : null, Recommended = recommended, Options = new(Startup: !recommended)
        };
    }

    internal void Remember(InstalledEdition release)
    {
        var doc = release.Original;
        var index = new PublicationIndex(release.Version.Revision, null, DateTimeOffset.Now,
            [new(doc.Id, doc.Title, doc.Author ?? "", "", release.Version)]);
        store.Save(CacheKey, index);
        Index = index;
    }

    internal void Seed(InstalledEdition release)
    {
        if (Index?.Items is [var item] && item.Id == release.Original.Id) return;
        Index = new(release.Version.Revision, null, DateTimeOffset.MinValue,
            [new(release.Original.Id, release.Original.Title, release.Original.Author ?? "", "", release.Version)]);
    }

    public ShelfEntry Install(InstalledEdition release, ShelfEntry? existing, Manifest document)
    {
        if (release.Source != source.Key || Find(release.Original.Id) is { } current && current != existing)
            throw new InvalidDataException("此清单已下载，请刷新后重试。");
        if (existing == null)
            return library.Install(store.NewPath(), release);
        if (existing.Working != null || existing.Document.Id != release.Original.Id ||
            existing.Installed != null && existing.Installed.Source != source.Key)
            throw new InvalidDataException("请先处理现有清单中的编辑。");
        if (existing.Installed == null && (ReferenceEquals(document, existing.Document) || existing.LastHash == release.Hash))
        {
            library.Associate(existing, release);
            return existing;
        }
        if (recommended) document = release.Original;
        if (existing.Installed != null) release = release with { Options = existing.Installed.Options };
        if (!HasHistory) Remember(release);
        library.Replace(existing, document, release, existing.LastHash!);
        return existing;
    }

    public bool CanAutoUpdate(ShelfEntry entry) => !entry.Modified && entry.Working == null &&
        entry.Error == null && entry.Pending == null && entry.Installed is { Pinned: false } installed &&
        installed.Source == Address && Index?.Items.SingleOrDefault()?.Id == entry.Document.Id;
}

public sealed record InstalledEdition(string Source, Edition Version, Manifest Original, string Hash, bool Pinned = false)
{
    // 安装时直接写入校验过的发布原文，避免改变仓库文件的换行和字段顺序。
    [System.Text.Json.Serialization.JsonIgnore] internal byte[]? PublishedBytes { get; init; }
    public bool Recommended { get; init; }
    public SubscriptionOptions Options { get; init; } = new();
}
public sealed record SavedState(Manifest Document, InstalledEdition? Installed);
public sealed record PendingWrite(string Hash, InstalledEdition? Installed);

public sealed partial class ManifestLibrary
{
    private static void MarkModified(ShelfEntry entry) => entry.Modified = entry.Installed is { } installed &&
        !JsonSerializer.SerializeToUtf8Bytes(entry.Document, ManifestFormat.Json).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(installed.Original, ManifestFormat.Json));

    public ShelfEntry Edit(ShelfEntry entry)
    {
        if (IsReadOnly(entry)) throw new InvalidDataException("推荐清单只读，请先另存为本地清单。");
        if (entry.IsDraft || entry.Pending != null) throw new InvalidDataException("请先刷新原文件。");
        return entry.Working ?? new ShelfEntry
        {
            Key = entry.Key, Document = CopyDocument(entry.Document),
            OriginalPath = entry.Source, OriginalHash = entry.LastHash
        };
    }

    public void Discard(ShelfEntry owner)
    {
        Save(owner with { Working = null });
        owner.Working = null;
    }

    internal void Associate(ShelfEntry entry, InstalledEdition release)
    {
        if (entry.Source == null || entry.Pending != null || Hash(files.Read(entry.Source)) != entry.LastHash)
            throw new IOException("原文件已改变，请刷新后重试。");
        release = release with { PublishedBytes = null };
        Save(entry with { Installed = release });
        entry.Installed = release;
        MarkModified(entry);
    }

    public ShelfEntry SaveOriginal(ShelfEntry draft)
    {
        var owner = entries.Find(e => !e.IsDraft && e.Key == draft.Key);
        if (owner == null || !Same(owner.Source, draft.OriginalPath!) || draft.OriginalHash == null)
            throw new IOException("原文件关联已改变。");
        if (IsReadOnly(owner)) throw new InvalidDataException("推荐清单只读。");
        if (owner.Pending is { } pending)
        {
            Refresh(owner);
            if (owner.Pending == null && owner.LastHash == pending.Hash &&
                JsonSerializer.SerializeToUtf8Bytes(owner.Document, ManifestFormat.Json).AsSpan()
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(draft.Document, ManifestFormat.Json))) return owner;
        }
        if (!draft.Changed) { Refresh(owner); return owner; }
        Replace(owner, draft.Document, owner.Installed, draft.OriginalHash);
        return owner;
    }

    internal ShelfEntry Install(string path, InstalledEdition release)
    {
        var bytes = release.PublishedBytes ?? ManifestFormat.Export(release.Original);
        release = release with { PublishedBytes = null };
        var entry = new ShelfEntry { Document = release.Original, Source = path, Installed = release, LastHash = Hash(bytes) };
        files.Write(path, bytes, null);
        Save(entry);
        entries.Insert(0, entry);
        return entry;
    }

    // 先记录目标摘要，崩溃重启后按磁盘实际内容完成提交或退回原版本。
    internal void Replace(ShelfEntry entry, Manifest document, InstalledEdition? release, string expected)
    {
        if (entry.Pending != null || entry.Source == null || entry.LastHash != expected)
            throw new IOException("原文件关联已改变，请先核对。");
        var original = files.Read(entry.Source);
        if (Hash(original) != expected)
            throw new IOException("原文件已在外部更改，请先核对。当前编辑已保留。");
        var bytes = release?.PublishedBytes != null && ReferenceEquals(document, release.Original)
            ? release.PublishedBytes : ManifestFormat.Rewrite(document, original);
        if (release?.PublishedBytes != null) release = release with { PublishedBytes = null };
        var pending = new PendingWrite(Hash(bytes), release);
        if (pending.Hash != expected)
        {
            Save(entry with { Pending = pending });
            entry.Pending = pending;
            try { files.Write(entry.Source, bytes, expected); }
            catch
            {
                entry.Pending = null;
                Save(entry);
                throw;
            }
        }
        Finish(entry, document, pending);
    }

    private void Finish(ShelfEntry entry, Manifest document, PendingWrite pending)
    {
        var previous = new SavedState(entry.Document, entry.Installed);
        Save(entry with { Pending = null, Previous = previous, Document = document,
            Installed = pending.Installed, LastHash = pending.Hash, Working = null });
        entry.Previous = previous;
        entry.Pending = null;
        entry.Working = null;
        entry.Installed = pending.Installed;
        entry.Document = document;
        entry.LastHash = pending.Hash;
        entry.Error = null;
        MarkModified(entry);
    }

    public void Restore(ShelfEntry entry)
    {
        if (IsReadOnly(entry)) throw new InvalidDataException("请从推荐课程库选择发布版本。");
        if (entry.Working != null || entry.Previous is not { } last)
            throw new InvalidDataException("请先处理未保存编辑，或确认有可恢复的版本。");
        var old = last.Installed;
        if (old?.Source != entry.Installed?.Source) old = entry.Installed;
        if (old != null && entry.Installed != null) old = old with { Options = entry.Installed.Options, Recommended = entry.Installed.Recommended };
        if (old != null && old.Version.ContentId != entry.Installed?.Version.ContentId)
            old = old with { Pinned = true };
        Replace(entry, last.Document, old, entry.LastHash!);
    }
}
