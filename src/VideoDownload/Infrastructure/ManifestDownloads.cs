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

/// <summary>仅由本地清单和已绑定的历史进入。文件始终由原站点检查和下载。</summary>
public sealed class ManifestDownloads(ManifestLibrary library, Sites sites, InputResolver resolver) : ILibraryCatalog
{
    private const string Folder = "manifest:path";
    private const string SiteId = "local-manifest";
    private static readonly FolderRule KeepFolders = new(Folder, "保留清单目录层级");
    public string Id => SiteId;
    public string Name => "本地清单";
    public bool Matches(string input) => false;

    public static InputRequest Request(ShelfEntry entry, ManifestNode target, bool mainland) =>
        new(new(SiteId, $"{entry.Key:N}:{entry.LastHash}:{(mainland ? 1 : 0)}:{Fingerprint(target.Id)}"));

    private static string Fingerprint(string id) => ManifestLibrary.Hash(Encoding.UTF8.GetBytes(id));

    // 单独打开站点目录时不改变其默认选择、授权和重试入口，只在外层补齐清单路径。
    public static Catalog WithFolders(Catalog catalog, IReadOnlyList<ManifestNode> parents)
    {
        if (parents.Count == 0) return catalog;
        var root = catalog.Root;
        foreach (var parent in parents)
        {
            var folder = Directory(parent);
            folder.Children.Add(root);
            root = folder;
        }
        return catalog with { Root = root, Folders = [KeepFolders, .. catalog.Folders] };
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
        Node? Build(ManifestNode item)
        {
            token.ThrowIfCancellationRequested();
            if (item.Type == "group")
            {
                var group = Directory(item);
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

        var selected = Build(target) ?? throw new InvalidDataException("当前目录没有资源入口。");
        var signature = ManifestLibrary.Hash(JsonSerializer.SerializeToUtf8Bytes(bindings));
        if (parts.Length == 5 && parts[4] != signature)
            throw new InvalidDataException("原入口处理方已变化，请从清单重新选择。");
        var origin = parts.Length == 4 ? input + ":" + signature : input;
        var catalog = new Catalog(Id, selected.Title, origin, null, selected, selected.Id,
            [selected.Id], [new("全部选择", selected.Id)], parents.Count == 0 && selected.Folder != null
                ? [KeepFolders] : []);
        return Task.FromResult(WithFolders(catalog, parents));
    }

    private static Node Directory(ManifestNode item) => new("item:" + item.Id, item.Title) { Folder = Folder };

    public Task<Availability> Inspect(Resource file, Options options, CancellationToken token) =>
        throw new NotSupportedException();
    public Task Download(Output output, string work, bool allowRestart, IProgress<Transfer> progress,
        CancellationToken token) => throw new NotSupportedException();
}
