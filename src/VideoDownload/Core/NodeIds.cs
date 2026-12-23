namespace VideoDownload.Core;

/// <summary>同一目录共用位置索引。只索引节点 ID，允许不同位置引用同一份资源。</summary>
internal sealed class NodeIds
{
    private readonly HashSet<string> ids = [];

    internal static InvalidDataException Duplicate() => new("目录中存在重复节点，请重新解析。");

    public static NodeIds Bind(Node root)
    {
        var index = new NodeIds();
        index.Add([root]);
        return index;
    }

    // 失效页仍可供恢复使用，不能占用新身份的位置。嵌套加载器可能已先行失效。
    public void Detach(IEnumerable<Node> roots)
    {
        foreach (var node in roots.SelectMany(n => n.CurrentTree()))
        {
            if (node.TreeIds != this) continue;
            ids.Remove(node.Id);
            node.TreeIds = null;
        }
    }

    // 收齐并检查整页后再发布，失败时不污染索引。
    public void Add(IEnumerable<Node> incoming)
    {
        var added = new Dictionary<string, Node>();
        foreach (var node in incoming.SelectMany(n => n.CurrentTree()))
            if (!added.TryAdd(node.Id, node) || ids.Contains(node.Id))
                throw Duplicate();

        foreach (var node in added.Values)
        {
            ids.Add(node.Id);
            node.TreeIds = this;
        }
    }
}
