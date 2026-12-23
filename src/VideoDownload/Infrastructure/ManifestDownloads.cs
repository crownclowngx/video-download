using System.Text;
using VideoDownload.Manifests;

namespace VideoDownload.Infrastructure;

// 只有地址已经唯一确定文件时，才可在离线清单中直接列出。可用性仍由处理方逐项预检。
public interface IManifestFileSource
{
    Resource? DescribeFile(string input);
}

// 资源库内部入口不参与外部地址、账号列表或再次收藏。
public interface ILibraryCatalog : ISite { }

public interface IManifestOverview
{
    bool Applies(Manifest document, ManifestNode group);
    // 从下级目录或单文件进入时，仍在所属章节目录提供同一份说明。
    bool IncludeForDescendants => false;
    string Render(Manifest document, ManifestNode group);
}

/// <summary>仅由本地清单和已绑定的历史进入。文件始终由原站点检查和下载。</summary>
public sealed class ManifestDownloads(ManifestLibrary library, Sites sites, InputResolver resolver,
    IEnumerable<IManifestOverview>? overviews = null) : ILibraryCatalog
{
    private readonly IManifestOverview[] renderers = overviews?.ToArray() ?? [];
    private IManifestOverview? Renderer(Manifest document, ManifestNode group) =>
        renderers.FirstOrDefault(r => r.Applies(document, group));

    private const string Folder = "manifest:path";
    private const string SiteId = "local-manifest";
    private static readonly FolderRule KeepFolders = new(Folder, "保留清单目录层级");
    public string Id => SiteId;
    public string Name => "本地清单";
    // 本处理方只生成综合资料，引用已绑定清单、版本和章节。其他文件沿用各自处理方的判重规则。
    public bool StableOutputs => true;
    public bool Matches(string input) => false;

    public static InputRequest Request(ShelfEntry entry, ManifestNode target, bool mainland) =>
        new(new(SiteId, $"{entry.Key:N}:{entry.LastHash}:{(mainland ? 1 : 0)}:{Fingerprint(target.Id)}"));

    private static string Fingerprint(string id) => ManifestLibrary.Hash(Encoding.UTF8.GetBytes(id));

    // 单独打开站点目录时不改变其默认选择、授权和重试入口，只在外层补齐清单路径。
    public static Catalog WithFolders(Catalog catalog, IReadOnlyList<ManifestNode> parents)
    {
        if (parents.Count == 0) return catalog;
        return catalog with { Root = Wrap(catalog.Root, parents), Folders = [KeepFolders, .. catalog.Folders] };
    }

    private static Node Wrap(Node root, IReadOnlyList<ManifestNode> parents,
        ManifestNode? subject = null, Node? summary = null)
    {
        foreach (var parent in parents)
        {
            var folder = Directory(parent);
            if (parent == subject && summary != null) folder.Children.Add(summary);
            folder.Children.Add(root);
            root = folder;
        }
        return root;
    }

    public Task<Catalog> Resolve(string input, CancellationToken token)
    {
        var parts = input.Split(':');
        if (parts.Length is not (4 or 5) || !Guid.TryParseExact(parts[0], "N", out var key)
            || parts[2] is not ("0" or "1") ||
            library.Entries.FirstOrDefault(e => e.Key == key && !e.IsDraft) is not { } entry)
            throw new InvalidDataException("原清单未关联，请从资源库打开清单重新选择。");
        library.Refresh(entry);
        if (entry.Error != null || entry.LastHash != parts[1])
            throw new InvalidDataException("原清单已变化或无法读取，请从资源库重新打开并核对。");

        var parents = new List<ManifestNode>();
        ManifestNode? target = null;
        foreach (var position in entry.Document.Outline())
        {
            token.ThrowIfCancellationRequested();
            while (parents.Count >= position.Depth) parents.RemoveAt(parents.Count - 1);
            if (Fingerprint(position.Node.Id) == parts[3])
            {
                target = position.Node;
                break;
            }
            parents.Add(position.Node);
        }
        if (target == null) throw new InvalidDataException("清单中找不到原条目。");
        parents.Reverse();
        var bindings = new List<string?>();
        var summaries = new List<string>();
        Node Summary(ManifestNode subject)
        {
            var location = Fingerprint(subject.Id);
            var id = "overview:" + location;
            var key = $"{entry.Key:N}:{entry.LastHash}:{location}";
            summaries.Add(id);
            return new Node(id, "综合")
            {
                File = new(Id, key, "综合", "md", "", "", "overview") { Previewable = true }
            };
        }

        Node? Build(ManifestNode item)
        {
            token.ThrowIfCancellationRequested();
            if (item.Type == "group")
            {
                var group = Directory(item);
                if (Renderer(entry.Document, item) != null)
                    group.Children.Add(Summary(item));
                else if (item == target && parents.FirstOrDefault() is { } parent &&
                    Renderer(entry.Document, parent) is { IncludeForDescendants: false })
                    group.Children.Add(Summary(parent));
                foreach (var child in item.Children!)
                    if (Build(child) is { } node) group.Children.Add(node);
                return group.Children.Count == 0 ? null : group;
            }
            if (item.Type != "source") return null;
            var requests = resolver.Prepare(item.Address(parts[2] == "1")!);
            var request = requests.Length == 1 ? requests[0] : null;
            var owner = request?.Source.Site;
            bindings.Add(owner);
            if (owner != null && sites.All[owner] is IManifestFileSource source &&
                source.DescribeFile(request!.Source.Input) is { } file)
                return new("item:" + item.Id, item.Title) { File = file };

            // 普通站点延迟到用户勾选并核对时再解析。多文件入口需独立使用原站点的范围和选项。
            return new("item:" + item.Id, item.Title)
            {
                LoaderSite = owner, RefreshOnIdentityChange = true,
                LoadPage = async ct =>
                {
                    if (owner == null) throw new InvalidDataException("暂不支持或无法唯一识别该地址。");
                    var result = await resolver.Resolve(request!, ct);
                    if (result is InputFailure failure)
                    {
                        if (failure.LoginSite != null) throw new LoginRequired(failure.Reason, failure.LoginSite);
                        throw new InvalidDataException(failure.Reason);
                    }
                    var catalog = ((ResolvedInput)result).Catalog;
                    if (catalog.Root is not { File: { } resource, HasMore: false, Children.Count: 0 })
                        throw new InvalidDataException("该入口包含独立目录，请在清单中单独点击下载。");
                    return new([new Node("file:" + item.Id, item.Title) { File = resource }]);
                }
            };
        }

        var selected = Build(target);
        // 仅包装已选分支，避免从单文件进入时连带选择同级文件。
        var subject = summaries.Count == 0 ? parents.FirstOrDefault(p =>
            Renderer(entry.Document, p)?.IncludeForDescendants == true) : null;
        if (selected == null && subject != null && target.Type == "group") selected = Directory(target);
        if (selected == null) throw new InvalidDataException("当前目录没有资源入口。");
        var inherited = subject == null ? null : Summary(subject);
        var root = Wrap(selected, parents, subject, inherited);
        string[] initial = inherited == null ? [selected.Id] : [selected.Id, inherited.Id];
        if (summaries.Count > 0) bindings.AddRange(summaries);
        var signature = ManifestLibrary.Hash(JsonSerializer.SerializeToUtf8Bytes(bindings));
        if (parts.Length == 5 && parts[4] != signature)
            throw new InvalidDataException("原入口处理方已变化，请从清单重新选择。");
        var origin = parts.Length == 4 ? input + ":" + signature : input;
        List<Scope> scopes = [new("全部选择", initial)];
        if (summaries.Count > 0) scopes.Add(new("综合", [.. summaries]));
        return Task.FromResult(new Catalog(Id, selected.Title, origin, null, root, selected.Id,
            initial, [.. scopes], root.Folder == null ? [] : [KeepFolders]));
    }

    private static Node Directory(ManifestNode item) => new("item:" + item.Id, item.Title) { Folder = Folder };

    private string Overview(ResourceRef file, Options options, string extension, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (file.Site != Id || options != new Options() ||
            !extension.Equals("md", StringComparison.OrdinalIgnoreCase) ||
            file.Key.Split(':') is not [var owner, var hash, var location] ||
            !Guid.TryParseExact(owner, "N", out var key))
            throw new InvalidDataException("清单综合资料仅支持 Markdown。");
        var document = library.ReadVersion(key, hash);
        var group = document.Outline().Select(p => p.Node).FirstOrDefault(n =>
            n.Type == "group" && Fingerprint(n.Id) == location);
        if (group == null || Renderer(document, group) is not { } overview)
            throw new InvalidDataException("清单中的综合资料已变化，请重新选择。");
        return overview.Render(document, group);
    }

    public Task<Availability> Inspect(Resource file, Options options, CancellationToken token)
    {
        var text = Overview(file.Reference, options, file.Extension, token);
        return Task.FromResult(new Availability(Bytes: Encoding.UTF8.GetByteCount(text), Extension: "md"));
    }

    public Task<FilePreview?> Preview(Resource file, Options options, CancellationToken token) =>
        Task.FromResult<FilePreview?>(new(Text: Overview(file.Reference, options, file.Extension, token)));

    public async Task Download(Output output, string work, bool allowRestart, IProgress<Transfer> progress,
        CancellationToken token)
    {
        var text = Overview(output.File, output.Options, Path.GetExtension(output.Path).TrimStart('.'), token);
        progress.Report(new("生成综合资料"));
        await File.WriteAllTextAsync(output.Path, text, token);
    }
}
