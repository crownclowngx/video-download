using System.Text.Json;
using System.Text.Json.Nodes;

namespace VideoDownload.Manifests;

public sealed record MergeChoice(string Path, string Local, string Remote);

/// <summary>按节点 ID 对齐同层条目。只合并明确独立的变化，冲突决策仅应用于本次预览。</summary>
public sealed class ManifestMerge
{
    private readonly JsonObject original, local, remote;
    private readonly List<MergeChoice> conflicts = [];
    private readonly List<string> changes = [];
    private readonly List<(string Id, string? Original, string? Local, string? Remote, string Path)> moves = [];
    public IReadOnlyList<MergeChoice> Conflicts => conflicts;
    public IReadOnlyList<string> Changes => changes;
    public int Added { get; }
    public int Removed { get; }
    public int Updated { get; }

    public ManifestMerge(Manifest baseline, Manifest current, Manifest incoming)
    {
        if (baseline.Id != current.Id || current.Id != incoming.Id ||
            !baseline.CanEdit || !current.CanEdit || !incoming.CanEdit)
            throw new InvalidDataException("无法合并不同编号或包含未知字段的清单。");
        original = Convert(baseline);
        local = Convert(current);
        remote = Convert(incoming);
        var before = baseline.Outline().ToDictionary(p => p.Node.Id);
        var edited = current.Outline().ToDictionary(p => p.Node.Id);
        var after = incoming.Outline().ToDictionary(p => p.Node.Id);
        Added = after.Keys.Except(before.Keys).Count();
        Removed = before.Keys.Except(after.Keys).Count();
        foreach (var (id, p) in after)
        {
            if (before.TryGetValue(id, out var from) && edited.TryGetValue(id, out var here) &&
                (here.Parent?.Id != from.Parent?.Id || p.Parent?.Id != from.Parent?.Id))
                moves.Add((id, from.Parent?.Id, here.Parent?.Id, p.Parent?.Id, here.Trail));
            if (!before.TryGetValue(id, out var old)) changes.Add("新增    " + p.Trail);
            else if (old.Parent?.Id != p.Parent?.Id || !SameFields(old.Node, p.Node))
            {
                Updated++;
                changes.Add("修改    " + p.Trail);
            }
        }
        foreach (var id in before.Keys.Except(after.Keys)) changes.Add("移除    " + before[id].Trail);
        Combine(null);
    }

    private static bool SameFields(ManifestNode a, ManifestNode b) =>
        a.Type == b.Type && a.Title == b.Title && a.DescriptionText == b.DescriptionText &&
        a.Url == b.Url && a.MainlandUrl == b.MainlandUrl && a.Date == b.Date &&
        a.BilibiliPublished == b.BilibiliPublished &&
        (a.Tags ?? []).SequenceEqual(b.Tags ?? []);

    private static JsonObject Convert(Manifest doc) => JsonSerializer.SerializeToNode(doc, ManifestFormat.Json)!.AsObject();

    public Manifest Resolve(IReadOnlyList<bool> useRemote)
    {
        if (useRemote.Count != conflicts.Count) throw new InvalidDataException("请先处理全部冲突。");
        var doc = Combine(useRemote).Deserialize<Manifest>(ManifestFormat.Json)!;
        ManifestFormat.Export(doc);
        return doc;
    }

    private JsonObject Combine(IReadOnlyList<bool>? choices)
    {
        int position = 0;
        bool Pick(string path, string a, string b)
        {
            if (choices != null) return choices[position++];
            conflicts.Add(new(path, a, b));
            return false;
        }
        static string Value(JsonNode? n) => n?.ToString() ?? "（未填写）";
        static string Describe(JsonObject? o) => o == null ? "已删除" : "保留整项 · " + Value(o["title"]);
        static Dictionary<string, JsonObject> Map(JsonArray array) =>
            array.Select(n => n!.AsObject()).ToDictionary(n => n["id"]!.GetValue<string>());

        JsonObject? Node(JsonObject? basis, JsonObject? mine, JsonObject? theirs, string parent, bool root = false)
        {
            if (JsonNode.DeepEquals(mine, basis)) return theirs;
            if (JsonNode.DeepEquals(theirs, basis) || JsonNode.DeepEquals(mine, theirs)) return mine;
            var path = parent + Value((mine ?? theirs!)["title"]);
            if (basis == null || mine == null || theirs == null ||
                !JsonNode.DeepEquals(mine["type"], theirs["type"]))
                return Pick(path, Describe(mine), Describe(theirs)) ? theirs : mine;

            var merged = new JsonObject();
            var children = root ? "items" : "children";
            var names = mine.Select(p => p.Key).Union(theirs.Select(p => p.Key));
            foreach (var name in names.Where(k => k != children))
            {
                var a = mine[name];
                var b = theirs[name];
                var field = name switch
                {
                    "title" => "标题", "description" => "说明", "mainlandUrl" => "大陆链接",
                    "bilibiliPublished" => "B 站发布状态",
                    "url" => "原版链接", "tags" => "标签", "author" => "作者", "revision" => "版本", _ => name
                };
                if (JsonNode.DeepEquals(a, basis[name]) ||
                    !JsonNode.DeepEquals(a, b) && !JsonNode.DeepEquals(b, basis[name]) &&
                    Pick(path + " / " + field, Value(a), Value(b))) a = b;
                if (a != null) merged[name] = a.DeepClone();
            }
            if (mine[children] is JsonArray left && theirs[children] is JsonArray right)
            {
                var old = Map(basis[children]?.AsArray() ?? []);
                var l = Map(left);
                var r = Map(right);
                var common = old.Keys.Where(id => l.ContainsKey(id) && r.ContainsKey(id)).ToHashSet();
                var a = l.Keys.Where(common.Contains).ToArray();
                var b = r.Keys.Where(common.Contains).ToArray();
                var prior = old.Keys.Where(common.Contains).ToArray();
                bool useRight = a.SequenceEqual(prior) || !b.SequenceEqual(prior) && !a.SequenceEqual(b) &&
                    Pick(path + " / 顺序", "保留本地顺序", "采用远端顺序");
                var order = new LinkedList<string>(useRight ? r.Keys : l.Keys);
                var nodes = new Dictionary<string, LinkedListNode<string>>();
                for (var n = order.First; n != null; n = n.Next) nodes[n.Value] = n;
                LinkedListNode<string>? anchor = null;
                foreach (var id in (useRight ? l.Keys : r.Keys).Reverse())
                    anchor = nodes.TryGetValue(id, out var found) ? found :
                        anchor == null ? order.AddLast(id) : order.AddBefore(anchor, id);
                var result = new JsonArray();
                foreach (var id in order)
                {
                    var child = Node(old.GetValueOrDefault(id), l.GetValueOrDefault(id),
                        r.GetValueOrDefault(id), path + " / ");
                    if (child != null) result.Add(child.Parent == null ? child : child.DeepClone());
                }
                merged[children] = result;
            }
            return merged;
        }
        if (moves.Count == 0) return Node(original, local, remote, "", true)!;

        // 先统一同一编号的归属，再比较字段，避免一边移动、另一边改名时重复插入。
        var trees = new[] { original, local, remote }.Select(t => t.DeepClone().AsObject()).ToArray();
        static Dictionary<string, JsonObject> Index(JsonObject root)
        {
            var index = new Dictionary<string, JsonObject>();
            void Visit(JsonArray branch)
            {
                foreach (var row in branch)
                {
                    var item = row!.AsObject();
                    index.Add(item["id"]!.GetValue<string>(), item);
                    if (item["children"] is JsonArray children) Visit(children);
                }
            }
            Visit(root["items"]!.AsArray());
            return index;
        }
        var indexes = trees.Select(Index).ToArray();
        foreach (var move in moves)
        {
            var target = move.Local == move.Original ? move.Remote : move.Local;
            if (move.Local != move.Remote && move.Local != move.Original && move.Remote != move.Original &&
                Pick(move.Path + " / 移动到", move.Local ?? "顶层", move.Remote ?? "顶层"))
                target = move.Remote;
            for (int i = 0; i < trees.Length; i++)
            {
                var item = indexes[i][move.Id];
                var branch = target == null ? trees[i]["items"] : indexes[i].GetValueOrDefault(target)?["children"];
                if (branch == item.Parent) continue;
                if (branch is not JsonArray list || branch.Root != trees[i])
                    throw new InvalidDataException("条目移动到新增或已删除的章节，请先核对目录。");
                for (JsonNode? ancestor = list; ancestor != null; ancestor = ancestor.Parent)
                    if (ancestor == item) throw new InvalidDataException("双方移动会导致目录循环。");
                item.Parent!.AsArray().Remove(item);
                list.Add(item);
            }
        }
        return Node(trees[0], trees[1], trees[2], "", true)!;
    }
}
