using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using VideoDownload.Manifests;

namespace VideoDownload.Infrastructure.Network;

/// <summary>匿名访问单个仓库文件。分支用于发现，下载始终使用已确定的提交。</summary>
internal sealed class GitCourses(SubscriptionSources http, string host, string repo, string branch, string[] path)
    : IPublicationSource
{
    private readonly string apiHost = host == "github.com" ? "api.github.com" : "gitee.com";
    private readonly string api = (host == "github.com" ? "https://api.github.com/repos/" :
        "https://gitee.com/api/v5/repos/") + repo + "/";
    private readonly string file = string.Join('/', path.Select(Uri.EscapeDataString));
    public string Key => $"https://{host}/{repo}/blob/{branch}/{file}";
    internal static string ObjectId(string? value) =>
        value != null && Regex.IsMatch(value, @"\A[0-9a-f]{40}\z") ? value :
            throw new InvalidDataException("无效的版本标识。");

    private async Task<JsonElement> Query(string suffix, CancellationToken ct) =>
        JsonSerializer.Deserialize<JsonElement>((await http.Request(api + suffix, ct, gitHost: apiHost)).Data!);

    private async Task<Edition> Tree(string revision, string date, string note, CancellationToken ct)
    {
        var tree = ObjectId(revision);
        if (host == "github.com")
        {
            var commit = await Query("git/commits/" + tree, ct);
            tree = ObjectId(commit.GetProperty("tree").GetProperty("sha").GetString());
        }
        for (int i = 0; i < path.Length; i++)
        {
            var name = path[i];
            var root = await Query("git/trees/" + tree, ct);
            if (root.GetProperty("truncated").GetBoolean() || root.GetProperty("sha").GetString() != tree)
                throw new InvalidDataException("仓库目录不完整。");
            var item = root.GetProperty("tree").EnumerateArray().SingleOrDefault(x => x.GetProperty("path").GetString() == name);
            if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("仓库中找不到订阅的文件。");
            tree = ObjectId(item.GetProperty("sha").GetString());
            if (item.GetProperty("type").GetString() == "tree") continue;
            if (item.GetProperty("type").GetString() != "blob" ||
                item.GetProperty("mode").GetString() is not ("100644" or "100755") || i != path.Length - 1)
                throw new InvalidDataException("请选择普通 JSON 文件。");
            var size = item.GetProperty("size").GetInt64();
            ManifestFormat.CheckSize(size);
            return new(revision, tree, size, date, note);
        }
        throw new InvalidDataException("请选择仓库中的文件。");
    }

    public async Task<PublicationIndex> Check(PublicationIndex? cached, CancellationToken ct)
    {
        var response = await http.Request(api + "branches/" + branch, ct, validator: cached?.Validator, gitHost: apiHost);
        if (response.Data == null) return cached! with { Checked = DateTimeOffset.Now };
        var commit = JsonSerializer.Deserialize<JsonElement>(response.Data).GetProperty("commit");
        var revision = ObjectId(commit.GetProperty("sha").GetString());
        var previous = cached?.Items.SingleOrDefault();
        var version = revision == cached?.Revision && previous != null ? previous.Version : await Tree(revision, "", "", ct);
        var item = previous == null ? new Recommendation("", path[^1], repo, "", version) : previous with { Version = version };
        return new(revision, response.Validator, DateTimeOffset.Now, [item]);
    }

    public async Task<bool> IsForward(string id, Edition installed, Edition next, CancellationToken ct)
    {
        var log = await Query($"commits?sha={ObjectId(next.Revision)}&per_page=100", ct);
        return log.EnumerateArray().Any(x => x.GetProperty("sha").GetString() == installed.Revision);
    }

    public async Task<Edition[]> History(string id, Edition current, CancellationToken ct)
    {
        var commits = await Query($"commits?sha={ObjectId(current.Revision)}&path={Uri.EscapeDataString(string.Join('/', path))}&per_page=30", ct);
        return commits.EnumerateArray().Select(c =>
        {
            var commit = c.GetProperty("commit");
            var date = commit.GetProperty("committer").GetProperty("date").GetDateTimeOffset();
            var message = commit.GetProperty("message").GetString()?.Split('\n')[0] ?? "";
            return new Edition(ObjectId(c.GetProperty("sha").GetString()), "", 0,
                date.ToString("yyyy-MM-dd"), message[..Math.Min(message.Length, 200)]);
        }).ToArray();
    }

    public Task<Edition> Resolve(string id, Edition edition, CancellationToken ct) =>
        Tree(edition.Revision, edition.Date, edition.Note, ct);

    public async Task<RemoteFile> Fetch(string id, Edition? version, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(version);
        var revision = ObjectId(version.Revision);
        var rawHost = host == "github.com" ? "raw.githubusercontent.com" : "gitee.com";
        var url = host == "github.com" ? $"https://{rawHost}/{repo}/{revision}/{file}" :
            $"https://{rawHost}/{repo}/raw/{revision}/{file}";
        var bytes = (await http.Request(url, ct, ManifestFormat.MaxBytes, gitHost: rawHost)).Data!;
        VerifyBlob(bytes, version.ContentId);
        return new(version, bytes);
    }

    internal static void VerifyBlob(byte[] bytes, string blob)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"blob {bytes.Length}\0")));
        hash.AppendData(bytes);
        if (Convert.ToHexStringLower(hash.GetHashAndReset()) != blob)
            throw new InvalidDataException("内容与所选版本不符，请重新检查更新。");
    }
}
