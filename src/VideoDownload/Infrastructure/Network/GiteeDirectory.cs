using LibGit2Sharp;
using VideoDownload.Manifests;

namespace VideoDownload.Infrastructure.Network;

public sealed class GiteeDirectory(GiteeRepository git) : IRecommendationDirectory
{
    internal const string Root = "https://gitee.com/crownclowngx/download-resource";
    private const string Prefix = Root + "/blob/master/";
    public string Key => Root + "/tree/master#git-directory";

    // 随应用发放的摘要仅用于完全相同的文件对象。新文件也能直接发现，无须发布者维护索引。
    private sealed record Summary(string Id, string Title, string Publisher, string SummaryText, string[] Tags, long Bytes);
    private static readonly Dictionary<string, Summary> Summaries = JsonSerializer.Deserialize<Dictionary<string, Summary>>(
        typeof(GiteeDirectory).Assembly.GetManifestResourceStream("recommended.json")!)!;

    private static string Address(string path) => Prefix + string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    public IPublicationSource Open(string address)
    {
        if (!address.StartsWith(Prefix, StringComparison.Ordinal)) throw new InvalidDataException("推荐地址无效。");
        var path = Uri.UnescapeDataString(address[Prefix.Length..]);
        if (Address(path) != address || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
            path.Split('/').Any(s => string.IsNullOrWhiteSpace(s) || s is "." or ".." || s.Contains('\\') || s.Any(char.IsControl)))
            throw new InvalidDataException("推荐文件路径无效。");
        return new FileSource(git, address, path);
    }

    private static Recommendation Item(string path, string revision, string blob)
    {
        var address = Address(path);
        if (Summaries.TryGetValue(blob, out var s))
            return new(s.Id, s.Title, s.Publisher, s.SummaryText, new(revision, blob, s.Bytes, "", ""), address, s.Tags);
        var name = Path.GetFileNameWithoutExtension(path);
        return new("", string.IsNullOrWhiteSpace(name) ? path : name, "Gitee", path,
            new(revision, blob, 0, "", "", MetadataOnly: true), address);
    }

    public Task<PublicationIndex> Check(PublicationIndex? cached, CancellationToken ct) =>
        git.Read(null, true, (_, commit) =>
        {
            if (cached?.Revision == commit.Sha) return cached with { Checked = DateTimeOffset.Now };
            List<Recommendation> items = [];
            foreach (var (path, blob) in GiteeRepository.Files(commit.Tree, ct))
            {
                var item = Item(path, commit.Sha, blob);
                if (item.Address!.Length <= 4096 && ManifestFormat.ValidUrl(item.Address)) items.Add(item);
            }
            return new PublicationIndex(commit.Sha, null, DateTimeOffset.Now, [.. items]);
        }, ct);

    private sealed class FileSource(GiteeRepository git, string address, string path) : IPublicationSource
    {
        public string Key => address;
        private string Blob(Commit c) => GiteeRepository.BlobId(c, path) ??
            throw new InvalidDataException("提交中找不到推荐文件。");

        public Task<PublicationIndex> Check(PublicationIndex? cached, CancellationToken ct) =>
            git.Read(null, false, (_, commit) =>
            {
                var item = Item(path, commit.Sha, Blob(commit));
                if (item.Id.Length == 0 && cached?.Items is [var prior]) item = item with { Id = prior.Id };
                return new PublicationIndex(commit.Sha, null, DateTimeOffset.Now, [item]);
            }, ct);

        public Task<bool> IsForward(string id, Edition installed, Edition next, CancellationToken ct) =>
            git.Read(next.Revision, false, (repo, commit) =>
            {
                foreach (var ancestor in repo.Commits.QueryBy(new CommitFilter { IncludeReachableFrom = commit }))
                {
                    ct.ThrowIfCancellationRequested();
                    if (ancestor.Sha == installed.Revision) return true;
                }
                return false;
            }, ct);

        public Task<Edition[]> History(string id, Edition current, CancellationToken ct) =>
            git.Read(current.Revision, false, (repo, head) =>
            {
                List<Edition> entries = [];
                foreach (var commit in repo.Commits.QueryBy(new CommitFilter { IncludeReachableFrom = head }))
                {
                    ct.ThrowIfCancellationRequested();
                    var blob = GiteeRepository.BlobId(commit, path);
                    if (blob == null || commit.Parents.Any(p => GiteeRepository.BlobId(p, path) == blob)) continue;
                    var note = commit.MessageShort;
                    entries.Add(new(commit.Sha, blob, 0, commit.Committer.When.ToString("yyyy-MM-dd"),
                        note[..Math.Min(note.Length, 200)], MetadataOnly: true));
                    if (entries.Count == 30) break;
                }
                return entries.ToArray();
            }, ct);

        public Task<Edition> Resolve(string id, Edition version, CancellationToken ct) =>
            git.Read(version.Revision, false, (_, commit) => version with { ContentId = Blob(commit) }, ct);

        public async Task<RemoteFile> Fetch(string id, Edition? version, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(version);
            var expected = await Resolve(id, version, ct).ConfigureAwait(false);
            if (expected.ContentId != version.ContentId) throw new InvalidDataException("推荐文件与所选提交不匹配。");
            var bytes = await git.Blob(expected.ContentId, ct).ConfigureAwait(false);
            if (!version.MetadataOnly && bytes.LongLength != version.Bytes) throw new InvalidDataException("推荐文件长度不符。");
            return new(version with { Bytes = bytes.LongLength, MetadataOnly = false }, bytes);
        }
    }
}
