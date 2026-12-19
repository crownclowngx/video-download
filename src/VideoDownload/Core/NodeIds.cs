namespace VideoDownload.Core;

/// <summary>同一目录共用位置索引。只索引节点 ID，允许不同位置引用同一份资源。</summary>
internal sealed class NodeIds
{
    private readonly HashSet<string> ids = [];

    internal static InvalidDataException Duplicate() => new("目录中存在重复节点，请重新解析。");

    public static NodeIds Bind(Node root)
    {
        var index = new NodeIds();
        index.Replace([], [root]);
        return index;
    }

    // 恢复嵌套目录后再检查完整的新子树。校验失败时旧索引、已发布的页和游标均不变。
    public void Replace(IEnumerable<Node> previous, IEnumerable<Node> incoming)
    {
        var removed = previous.SelectMany(n => n.Walk()).ToArray();
        var reusable = removed.Select(n => n.Id).ToHashSet();
        var added = new Dictionary<string, Node>();
        foreach (var node in incoming.SelectMany(n => n.Walk()))
            if (!added.TryAdd(node.Id, node) || ids.Contains(node.Id) && !reusable.Contains(node.Id))
                throw Duplicate();

        foreach (var node in removed)
        {
            ids.Remove(node.Id);
            node.TreeIds = null;
        }
        foreach (var node in added.Values)
        {
            ids.Add(node.Id);
            node.TreeIds = this;
        }
    }
}
