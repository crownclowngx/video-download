using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using VideoDownload.Manifests;

namespace VideoDownload.Infrastructure.Network;

/// <summary>公开仓库只读访问。仅信任登记的清单，更新始终固定到检查时的提交。</summary>
public sealed class GiteeCourses(ITransferBudget budget, HttpMessageHandler? handler = null) : IPublicationSource, IDisposable
{
    private const string Repo = "crownclowngx/download-resource";
    private const string Api = "https://gitee.com/api/v5/repos/" + Repo + "/";
    private const string Branch = "master";
    public string Key => "gitee/" + Repo + "/" + Branch;
    private sealed record Course(string File, string Id, string Name, string Publisher, string Summary);
    private static readonly Course[] Courses =
    [
        new("PIRSA.json", "pirsa-courses", "PIRSA 物理课程 / Physics Courses",
            "Perimeter Institute", "按主题与开课年份编排  ·  中英双语  ·  视频与课件")
    ];

    private readonly HttpClient client = new(handler ?? new SocketsHttpHandler
        { AllowAutoRedirect = false, UseCookies = false });
    public void Dispose() => client.Dispose();

    private static string ObjectId(string? value) =>
        value != null && Regex.IsMatch(value, @"\A[0-9a-f]{40}\z") ? value :
            throw new InvalidDataException("无效的版本标识。");

    private async Task<(byte[]? Data, string? Validator)> Get(string url, CancellationToken ct,
        string? validator = null, int limit = 1024 * 1024, bool raw = false)
    {
        var uri = new Uri(url);
        for (int i = 0; i < 4; i++)
        {
            if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                uri.IdnHost != "gitee.com" && !(raw && uri.IdnHost == "raw.giteeusercontent.com"))
                throw new InvalidDataException("推荐来源跳转到未授权地址。");
            using var lease = await budget.Acquire(uri.IdnHost, ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (validator != null && System.Net.Http.Headers.EntityTagHeaderValue.TryParse(validator, out var tag))
                request.Headers.IfNoneMatch.Add(tag);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotModified && validator != null)
                return (null, validator);
            if (raw && (int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                uri = new Uri(uri, location);
                continue;
            }
            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException("无法获取推荐课程。", null, response.StatusCode);
            if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("推荐来源响应过大。");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var data = new MemoryStream();
            var buffer = new byte[65536];
            while (true)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var n = await stream.ReadAsync(buffer, timeout.Token);
                if (n == 0) break;
                if (data.Length + n > limit) throw new InvalidDataException("推荐来源响应过大。");
                data.Write(buffer, 0, n);
                await budget.Wait(n, ct);
            }
            return (data.ToArray(), response.Headers.ETag?.ToString());
        }
        throw new InvalidDataException("下载地址重定向次数过多。");
    }

    private async Task<JsonElement> Query(string path, CancellationToken ct) =>
        JsonSerializer.Deserialize<JsonElement>((await Get(Api + path, ct)).Data!);

    private async Task<Recommendation[]> Tree(string revision, string date, string note, CancellationToken ct)
    {
        var root = await Query("git/trees/" + ObjectId(revision), ct);
        if (root.GetProperty("truncated").GetBoolean() || root.GetProperty("sha").GetString() != revision)
            throw new InvalidDataException("仓库目录不完整。");
        var files = root.GetProperty("tree").EnumerateArray().Where(x =>
            x.GetProperty("type").GetString() == "blob" && x.GetProperty("mode").GetString() == "100644")
            .ToDictionary(x => x.GetProperty("path").GetString()!);
        return Courses.Where(c => files.ContainsKey(c.File)).Select(c =>
        {
            var f = files[c.File];
            var size = f.GetProperty("size").GetInt64();
            ManifestFormat.CheckSize(size);
            return new Recommendation(c.Id, c.Name, c.Publisher, c.Summary,
                new(revision, ObjectId(f.GetProperty("sha").GetString()), size, date, note));
        }).ToArray();
    }

    public async Task<PublicationIndex> Check(PublicationIndex? cached, CancellationToken ct)
    {
        var (data, tag) = await Get(Api + "branches/" + Branch, ct, cached?.Validator);
        if (data == null) return cached! with { Checked = DateTimeOffset.Now };
        var commit = JsonSerializer.Deserialize<JsonElement>(data).GetProperty("commit");
        var revision = ObjectId(commit.GetProperty("sha").GetString());
        var items = revision == cached?.Revision ? cached.Items : await Tree(revision, "", "", ct);
        return new(revision, tag, DateTimeOffset.Now, items);
    }

    public async Task<bool> IsForward(string id, Edition installed, Edition next, CancellationToken ct)
    {
        var log = await Query($"commits?sha={ObjectId(next.Revision)}&per_page=100", ct);
        return log.EnumerateArray().Any(x => x.GetProperty("sha").GetString() == installed.Revision);
    }

    public async Task<Edition[]> History(string id, Edition current, CancellationToken ct)
    {
        var course = Courses.Single(c => c.Id == id);
        var commits = await Query($"commits?sha={ObjectId(current.Revision)}&path={course.File}&per_page=30", ct);
        return commits.EnumerateArray().Select(c =>
        {
            var commit = c.GetProperty("commit");
            var date = commit.GetProperty("committer").GetProperty("date").GetDateTimeOffset();
            var message = commit.GetProperty("message").GetString()?.Split('\n')[0] ?? "";
            return new Edition(ObjectId(c.GetProperty("sha").GetString()), "", 0,
                date.ToString("yyyy-MM-dd"), message[..Math.Min(message.Length, 200)]);
        }).ToArray();
    }

    public async Task<Edition> Resolve(string id, Edition edition, CancellationToken ct)
    {
        var items = await Tree(edition.Revision, edition.Date, edition.Note, ct);
        return items.FirstOrDefault(c => c.Id == id)?.Version ?? throw new InvalidDataException("该版本未包含此清单。");
    }

    public async Task<byte[]> Fetch(string id, Edition version, CancellationToken ct)
    {
        var file = Courses.Single(c => c.Id == id).File;
        var url = $"https://gitee.com/{Repo}/raw/{ObjectId(version.Revision)}/{file}";
        var (bytes, _) = await Get(url, ct, limit: ManifestFormat.MaxBytes, raw: true);
        // 与 Git 的文件对象编号互操作。它只标识内容，发布者信任来自受限的 HTTPS 来源。
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"blob {bytes!.Length}\0")));
        hash.AppendData(bytes);
        if (Convert.ToHexStringLower(hash.GetHashAndReset()) != version.ContentId)
            throw new InvalidDataException("内容与所选版本不符，请重新检查更新。");
        return bytes;
    }
}
