using System.Text.Json;

namespace VideoDownload.Manifests;

public sealed class ManifestEditor
{
    private sealed record Step(byte[] Content, string? Focus);
    private readonly List<Step> undo = [], redo = [];
    private string? editing;
    public ShelfEntry Draft { get; }
    public Manifest Document => Draft.Document;
    public Position? Current => Draft.Focus == null ? null : Document.Outline().FirstOrDefault(p => p.Node.Id == Draft.Focus);
    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;

    public ManifestEditor(ShelfEntry draft)
    {
        if (!draft.IsDraft || !draft.Document.CanEdit) throw new InvalidDataException("仅可编辑本地草稿。");
        Draft = draft;
    }

    private Step Capture() => new(JsonSerializer.SerializeToUtf8Bytes(Document, ManifestFormat.Json), Draft.Focus);

    private void Restore(Step step)
    {
        Draft.Document = JsonSerializer.Deserialize<Manifest>(step.Content, ManifestFormat.Json)!;
        Select(step.Focus);
    }

    public void Select(string? id)
    {
        Draft.Focus = id;
        editing = null;
    }

    // 同一个输入框连续输入合为一次撤销。结构操作总是独立成步。
    public void Change(Action change, string? field = null)
    {
        if (field == null || editing != field)
        {
            undo.Add(Capture());
            while (undo.Count > 1 && (undo.Count > 50 || undo.Sum(s => s.Content.Length) > 16 * 1024 * 1024))
                undo.RemoveAt(0);
        }
        editing = field;
        redo.Clear();
        change();
        if (field == null)
        {
            try { ManifestFormat.CheckStructure(Document); }
            catch (InvalidDataException)
            {
                Restore(undo[^1]);
                undo.RemoveAt(undo.Count - 1);
                throw;
            }
        }
        Draft.Changed = true;
    }

    public void Undo(bool forward = false)
    {
        var from = forward ? redo : undo;
        if (from.Count == 0) return;
        (forward ? undo : redo).Add(Capture());
        Restore(from[^1]);
        from.RemoveAt(from.Count - 1);
        Draft.Changed = true;
    }

    public void Add(string type, params string[] urls)
    {
        var at = Current;
        var list = at?.Node.Children ?? at?.Siblings ?? Document.Items;
        int index = at == null || at.Node.Children != null ? list.Count : list.IndexOf(at.Node) + 1;
        Change(() =>
        {
            foreach (var url in urls.Length == 0 ? new string?[] { null } : urls)
            {
                var node = new ManifestNode
                {
                    Id = Guid.NewGuid().ToString("N"), Type = type, Url = url,
                    Title = url != null ? new Uri(url).Host : type switch
                    {
                        "group" => "新章节", "link" => "参考网页", "scheduled" => "新排期", _ => "新资源"
                    },
                    Children = type == "group" ? [] : null
                };
                list.Insert(index++, node);
                Select(node.Id);
            }
        });
    }

    public void Duplicate()
    {
        if (Current is not { } at) return;
        static ManifestNode Copy(ManifestNode n) => new()
        {
            Id = Guid.NewGuid().ToString("N"), Type = n.Type, Title = n.Title,
            DescriptionText = n.DescriptionText, Tags = n.Tags?.ToList(),
            Url = n.Url, MainlandUrl = n.MainlandUrl, BilibiliPublished = n.BilibiliPublished, Date = n.Date,
            Children = n.Children?.Select(Copy).ToList()
        };
        Change(() =>
        {
            var copy = Copy(at.Node);
            copy.Title += " · 副本";
            at.Siblings.Insert(at.Siblings.IndexOf(at.Node) + 1, copy);
            Select(copy.Id);
        });
    }

    public void Remove()
    {
        if (Current is not { } at) return;
        Change(() =>
        {
            at.Siblings.Remove(at.Node);
            Select(at.Parent?.Id);
        });
    }

    public void Reorder(int delta)
    {
        if (Current is not { } at) return;
        var i = at.Siblings.IndexOf(at.Node);
        if (i + delta < 0 || i + delta >= at.Siblings.Count) return;
        Change(() => (at.Siblings[i], at.Siblings[i + delta]) = (at.Siblings[i + delta], at.Siblings[i]));
    }

    public IEnumerable<Position> Destinations()
    {
        int? skip = null;
        foreach (var pos in Document.Outline())
        {
            if (pos.Depth > skip) continue;
            skip = null;
            if (pos.Node.Id == Draft.Focus) skip = pos.Depth;
            else if (pos.Node.Children != null) yield return pos;
        }
    }

    public void Move(string? groupId)
    {
        if (Current is not { } at) return;
        var destination = groupId == null ? Document.Items :
            Destinations().Single(p => p.Node.Id == groupId).Node.Children!;
        Change(() =>
        {
            at.Siblings.Remove(at.Node);
            destination.Add(at.Node);
        });
    }
}
