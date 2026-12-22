using VideoDownload.Manifests;

namespace VideoDownload.Infrastructure.Network;

/// <summary>仅扫描应用指定的公开仓库。地址来自固定提交的目录，清单正文不能指定订阅目标。</summary>
public sealed class GiteeDirectory(SubscriptionSources http) : IRecommendationDirectory
{
    private const string Repo = "crownclowngx/download-resource";
    private const string Api = "https://gitee.com/api/v5/repos/" + Repo + "/";
    public string Key => $"https://gitee.com/{Repo}/tree/master";

    public async Task<PublicationIndex> Check(PublicationIndex? cached, CancellationToken ct)
    {
        var branch = await http.Request(Api + "branches/master", ct, validator: cached?.Validator,
            gitHost: "gitee.com").ConfigureAwait(false);
        if (branch.Data == null) return cached! with { Checked = DateTimeOffset.Now };
        var commit = JsonSerializer.Deserialize<JsonElement>(branch.Data).GetProperty("commit");
        var revision = GitCourses.ObjectId(commit.GetProperty("sha").GetString());
        if (cached?.Revision == revision)
            return cached with { Checked = DateTimeOffset.Now, Validator = branch.Validator };
        var response = await http.Request(Api + "git/trees/" + revision + "?recursive=1", ct,
            gitHost: "gitee.com").ConfigureAwait(false);
        var root = JsonSerializer.Deserialize<JsonElement>(response.Data!);
        if (root.GetProperty("truncated").GetBoolean() || root.GetProperty("sha").GetString() != revision)
            throw new InvalidDataException("仓库目录不完整，已保留上次推荐。");

        var previous = cached?.Items.ToDictionary(i => i.Address!);
        List<Recommendation> items = [];
        foreach (var file in root.GetProperty("tree").EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var path = file.GetProperty("path").GetString();
            if (path == null || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                file.GetProperty("type").GetString() != "blob" ||
                file.GetProperty("mode").GetString() is not ("100644" or "100755")) continue;
            var size = file.GetProperty("size").GetInt64();
            if (size is <= 0 or > ManifestFormat.MaxBytes) continue;
            var segments = path.Split('/');
            if (segments.Any(p => string.IsNullOrWhiteSpace(p) || p is "." or ".." || p.Contains('\\') ||
                p.Any(char.IsControl))) continue;
            var source = new GitCourses(http, "gitee.com", Repo, "master", segments);
            if (source.Key.Length > 4096 || !ManifestFormat.ValidUrl(source.Key)) continue;
            var blob = GitCourses.ObjectId(file.GetProperty("sha").GetString());
            var version = new Edition(revision, blob, size, "", "");
            if (previous?.GetValueOrDefault(source.Key) is { } known && known.Version.ContentId == blob)
            {
                items.Add(known with { Version = version });
                continue;
            }

            var raw = await source.Fetch("", version, ct).ConfigureAwait(false);
            if (raw.Bytes.LongLength != size) throw new InvalidDataException("仓库文件大小与目录不符。");
            try
            {
                var doc = ManifestFormat.Parse(raw.Bytes);
                if (!doc.CanEdit) continue;
                var tags = doc.Tags?.ToArray() ?? [];
                var author = string.IsNullOrWhiteSpace(doc.Author) ? tags.FirstOrDefault() ?? Repo : doc.Author;
                var summary = doc.DescriptionText?.Split(['\r', '\n'], 2)[0] ?? string.Join(" · ", tags);
                items.Add(new(doc.Id, doc.Title, author, summary, version, source.Key, tags));
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                // 普通配置文件、损坏或不支持的清单不影响同一提交中的其他文件。
            }
        }
        return new(revision, branch.Validator, DateTimeOffset.Now, [.. items]);
    }
}
