using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VideoDownload.Manifests;

public interface IManifestFiles
{
    IEnumerable<Guid> Entries();
    byte[] Load(Guid key);
    void Save(Guid key, byte[] data);
    void Delete(Guid key);
    bool IsManaged(string path);
    byte[] Read(string path);
    void Write(string path, byte[] data, string? expectedHash);
}

public sealed record ShelfEntry
{
    public Guid Key { get; init; } = Guid.NewGuid();
    public required Manifest Document { get; set; }
    public string? Source { get; init; }
    public string? Focus { get; set; }
    public bool Changed { get; set; }
    public string? LastPath { get; set; }
    public string? LastHash { get; set; }
    public string? OriginalPath { get; init; }
    public string? OriginalHash { get; set; }
    public ShelfEntry? Working { get; set; }
    public InstalledEdition? Installed { get; set; }
    public PendingWrite? Pending { get; set; }
    public SavedState? Previous { get; set; }
    [JsonIgnore] public bool Modified { get; set; }
    [JsonIgnore] public bool IsDraft => Source == null;
    [JsonIgnore] public string? Error { get; set; }
}

public sealed partial class ManifestLibrary(IManifestFiles files)
{
    private readonly List<ShelfEntry> entries = [];
    public IReadOnlyList<ShelfEntry> Entries => entries;
    public bool IsReadOnly(ShelfEntry entry) => entry.Installed?.Recommended == true &&
        entry.Source != null && files.IsManaged(entry.Source);

    private void CheckDestination(string path)
    {
        if (entries.Any(e => IsReadOnly(e) && Same(e.Source, path)))
            throw new InvalidDataException("推荐清单只读，请另选本地路径。");
    }

    public int Unreadable { get; private set; }

    public void Load()
    {
        entries.Clear();
        Unreadable = 0;
        foreach (var key in files.Entries())
        {
            try
            {
                var entry = JsonSerializer.Deserialize<ShelfEntry>(files.Load(key), ManifestFormat.Json);
                if (entry?.Key != key || entry.Document == null) throw new InvalidDataException();
                ManifestFormat.CheckStructure(entry.Document);
                if (entry.IsDraft && !entry.Document.CanEdit) throw new InvalidDataException();
                if (entry.Working is { } draft)
                {
                    if (!draft.IsDraft || draft.Key != key || !draft.Document.CanEdit) throw new InvalidDataException();
                    ManifestFormat.CheckStructure(draft.Document);
                }
                entries.Add(entry);
                if (!entry.IsDraft) Refresh(entry);
                MarkModified(entry);
            }
            catch (Exception ex) when (FileProblem(ex)) { Unreadable++; }
        }
    }

    public static bool FileProblem(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or NotSupportedException;

    private static bool Same(string? left, string right) => string.Equals(left, right,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public ShelfEntry Open(string path, ShelfEntry? relocate = null)
    {
        var existing = entries.Find(e => Same(e.Source, path));
        if (relocate != null && IsReadOnly(relocate))
            throw new InvalidDataException("推荐清单不能重新定位。");
        if (relocate != null && existing != null && relocate != existing)
            throw new InvalidDataException("此文件已在资源库中。");
        var previous = relocate ?? existing;
        var bytes = files.Read(path);
        if (relocate == null && path.EndsWith(".draft.json", StringComparison.OrdinalIgnoreCase))
        {
            var backup = JsonSerializer.Deserialize<Recovery>(bytes, ManifestFormat.Json);
            if (backup?.LocalDraft is { } document)
            {
                ManifestFormat.CheckStructure(document);
                if (!document.CanEdit) throw new InvalidDataException("草稿中有无法编辑的字段。");
                var recovered = new ShelfEntry { Document = document, Focus = backup.Focus, Changed = true };
                entries.Insert(0, recovered);
                return recovered;
            }
        }
        if (previous != null && previous.Pending != null) Refresh(previous);
        if (previous?.Pending != null || relocate != null && previous?.Working != null)
            throw new InvalidDataException("请先处理现有清单的未完成保存或编辑。");
        var entry = new ShelfEntry
        {
            Key = previous?.Key ?? Guid.NewGuid(), Source = path,
            Installed = previous?.Installed, Working = previous?.Working, Previous = previous?.Previous,
            Document = ManifestFormat.Parse(bytes), LastHash = Hash(bytes)
        };
        if (entry.Installed != null && entry.Installed.Original.Id != entry.Document.Id)
            throw new InvalidDataException("文件编号与已关联的推荐清单不同。");
        MarkModified(entry);
        Save(entry);
        if (previous != null) entries[entries.IndexOf(previous)] = entry;
        else entries.Insert(0, entry);
        return entry;
    }

    // 批量生成综合资料时仅保留最近一次独立解析的只读快照，不引用阅读器或草稿中的可变对象。
    private sealed record ConfirmedVersion(Guid Key, string IndexHash, string Source, string Hash, Manifest Document);
    private volatile ConfirmedVersion? lastVersion;

    // 重启后也从持久化关联定位。每次仍核对关联与源文件，只有两者都没变时才省去整份清单的重复解析。
    internal Manifest ReadVersion(Guid key, string hash)
    {
        var index = files.Load(key);
        var indexHash = Hash(index);
        if (lastVersion is { } saved && saved.Key == key && saved.IndexHash == indexHash && saved.Hash == hash)
        {
            if (Hash(files.Read(saved.Source)) != hash) throw Changed();
            return saved.Document;
        }
        var entry = JsonSerializer.Deserialize<ShelfEntry>(index, ManifestFormat.Json);
        if (entry?.Key == key && entry.Source != null && entry.LastHash == hash)
        {
            var bytes = files.Read(entry.Source);
            if (Hash(bytes) != hash) throw Changed();
            var document = ManifestFormat.Parse(bytes);
            lastVersion = new(key, indexHash, entry.Source, hash, document);
            return document;
        }
        throw Changed();

        static InvalidDataException Changed() => new("原清单已变化，请重新打开并核对综合资料。");
    }

    public void Refresh(ShelfEntry entry)
    {
        if (entry.Source == null) return;
        try
        {
            var bytes = files.Read(entry.Source);
            var hash = Hash(bytes);
            if (entry.Pending is { } pending)
            {
                if (hash == pending.Hash)
                    Finish(entry, ManifestFormat.Parse(bytes), pending);
                else if (hash == entry.LastHash)
                {
                    Save(entry with { Pending = null });
                    entry.Pending = null;
                }
                else throw new InvalidDataException("上次保存中断后文件再次变化，请核对原文件。");
            }
            if (hash != entry.LastHash)
            {
                var document = ManifestFormat.Parse(bytes);
                if (entry.Installed != null && entry.Installed.Original.Id != document.Id)
                    throw new InvalidDataException("清单编号与推荐来源不一致。");
                Save(entry with { Document = document, LastHash = hash });
                entry.Document = document;
                entry.LastHash = hash;
                MarkModified(entry);
            }
            entry.Error = null;
        }
        catch (Exception ex) when (FileProblem(ex))
        {
            entry.Error = (ex is InvalidDataException ? ex.Message :
                ex is JsonException ? "JSON 格式错误。" : "无法读取文件或保存更新。") + " 显示上次有效版本。";
        }
    }

    public ShelfEntry Create()
    {
        var draft = new ShelfEntry { Document = Manifest.Create(), Changed = true };
        entries.Insert(0, draft);
        return draft;
    }

    private static Manifest CopyDocument(Manifest document)
    {
        if (!document.CanEdit) throw new InvalidDataException("含未知节点或扩展字段，仅可阅读。");
        var data = JsonSerializer.SerializeToUtf8Bytes(document, ManifestFormat.Json);
        return JsonSerializer.Deserialize<Manifest>(data, ManifestFormat.Json)!;
    }

    public void Save(ShelfEntry entry)
    {
        if (entry.IsDraft && entry.OriginalPath != null)
        {
            var owner = entries.Find(x => x.Key == entry.Key && !x.IsDraft)
                ?? throw new InvalidDataException("原清单不在资源库中。");
            if (owner.Pending != null) throw new IOException("请先刷新清单。");
            owner.Working = entry.Changed ? entry : null;
            entry = owner;
        }
        files.Save(entry.Key, JsonSerializer.SerializeToUtf8Bytes(entry, ManifestFormat.Json));
    }

    // 恢复文件仅保存编辑内容，禁止从用户提供的 JSON 恢复路径、文件关联或存储键。
    private sealed record Recovery(Manifest? LocalDraft, string? Focus);

    public void Backup(ShelfEntry draft, string path)
    {
        if (!path.EndsWith(".draft.json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请以 .draft.json 结尾保存恢复文件。");
        CheckDestination(path);
        var data = JsonSerializer.SerializeToUtf8Bytes(new Recovery(draft.Document, draft.Focus), ManifestFormat.Json);
        if (data.Length > ManifestFormat.MaxBytes) throw new InvalidDataException("草稿过大，请缩减内容。");
        files.Write(path, data, null);
    }

    public void Remove(ShelfEntry entry)
    {
        files.Delete(entry.Key);
        entries.Remove(entry);
    }

    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public void Export(ShelfEntry draft, string path, string? confirmedHash)
    {
        if (!draft.IsDraft) throw new InvalidOperationException();
        CheckDestination(path);
        if (HasConflict(draft, path, confirmedHash))
            throw new IOException("目标文件已在外部修改或移除，请另存副本。");
        var bytes = ManifestFormat.Export(draft.Document);
        files.Write(path, bytes, confirmedHash);
        draft.LastPath = path;
        draft.LastHash = Hash(bytes);
        if (Same(draft.OriginalPath, path)) draft.OriginalHash = draft.LastHash;
        draft.Changed = false;
    }

    public static bool HasConflict(ShelfEntry draft, string path, string? hash) =>
        Same(draft.LastPath, path) && draft.LastHash != hash ||
        Same(draft.OriginalPath, path) && draft.OriginalHash != hash;

    public string? ExistingHash(string path)
    {
        try { return Hash(files.Read(path)); }
        catch (FileNotFoundException) { return null; }
    }
}
