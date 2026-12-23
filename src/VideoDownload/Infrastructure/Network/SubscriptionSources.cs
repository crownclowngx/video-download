using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using VideoDownload.Manifests;

namespace VideoDownload.Infrastructure.Network;

/// <summary>仅用户明确添加的公开地址可以订阅。课程清单本身不能指定订阅目标。</summary>
public sealed class SubscriptionSources(ITransferBudget budget, HttpMessageHandler? handler = null)
    : ISubscriptionResolver, IDisposable
{
    private readonly HttpClient client = new(handler ?? PublicMediaHandler.PublicTransport());
    public void Dispose() => client.Dispose();

    private static Uri Parse(string input)
    {
        var address = input.Trim();
        if (address.Length > 4096 || !ManifestFormat.ValidUrl(address) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var u) || u.Scheme != "https" ||
            u.IdnHost.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请输入不含凭据的公开 HTTPS 链接。");
        return new UriBuilder(u) { Fragment = "" }.Uri;
    }

    public IPublicationSource Open(string address, string? digest = null)
    {
        var uri = Parse(address);
        var host = uri.IdnHost;
        var path = uri.AbsolutePath.TrimStart('/').Split('/').Select(Uri.UnescapeDataString).ToList();
        if (host == "raw.githubusercontent.com" && uri.IsDefaultPort)
        {
            if (path.Count >= 6 && path[2] == "refs" && path[3] == "heads") path.RemoveRange(2, 2);
            if (path.Count >= 4) path.Insert(2, "raw");
            host = "github.com";
        }
        if (uri.IsDefaultPort && host is "gitee.com" or "github.com" && path.Count >= 5 && path[2] is "blob" or "raw")
        {
            if (path.Count >= 7 && path[3] == "refs" && path[4] == "heads") path.RemoveRange(3, 2);
            if (path.Any(p => string.IsNullOrWhiteSpace(p) || p is "." or ".." || p.Contains('\\') || p.Any(char.IsControl)) ||
                path.Take(2).Any(p => !Regex.IsMatch(p, @"^[\w.-]+$")) || path.Skip(4).Any(p => p.Contains('/')))
                throw new InvalidDataException("仓库或文件路径无效。");
            var repo = string.Join('/', path.Take(2).Select(s => Uri.EscapeDataString(s.ToLowerInvariant())));
            return new GitCourses(this, host, repo, Uri.EscapeDataString(path[3]), path.Skip(4).ToArray());
        }
        if (host is "github.com" or "gitee.com" or "raw.githubusercontent.com")
            throw new InvalidDataException("请选择仓库中的具体文件链接。");
        var checksum = string.IsNullOrWhiteSpace(digest) ? null : Parse(digest).AbsoluteUri;
        if (checksum == uri.AbsoluteUri) throw new InvalidDataException("摘要地址不能与清单地址相同。");
        return new WebCourses(this, uri.AbsoluteUri, checksum);
    }

    internal sealed record Response(byte[]? Data, string? Validator, long? Length);
    internal async Task<Response> Request(string url, CancellationToken ct, int limit = 1024 * 1024,
        string? validator = null, bool head = false, string? gitHost = null, byte[]? uploadPack = null)
    {
        var uri = new Uri(url);
        for (int hop = 0; hop < 5; hop++)
        {
            if (uri.Scheme != "https" || uri.UserInfo.Length != 0 || uri.IsLoopback ||
                uri.HostNameType != UriHostNameType.Dns || !uri.IdnHost.Contains('.') ||
                gitHost != null && (!uri.IsDefaultPort || uri.IdnHost != gitHost &&
                    !(gitHost == "gitee.com" && uri.IdnHost == "raw.giteeusercontent.com")))
                throw new InvalidDataException("订阅地址发生不受支持的跳转。");
            using var lease = await budget.Acquire(uri.IdnHost, ct, TransferPurpose.Metadata).ConfigureAwait(false);
            using var req = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, uri);
            if (uploadPack != null)
            {
                req.Method = HttpMethod.Post;
                req.Headers.Add("Git-Protocol", "version=2");
                req.Headers.Accept.Add(new("application/x-git-upload-pack-result"));
                req.Content = new ByteArrayContent(uploadPack);
                req.Content.Headers.ContentType = new("application/x-git-upload-pack-request");
            }
            req.Headers.UserAgent.ParseAdd("Shiliu/1.0");
            if (EntityTagHeaderValue.TryParse(validator, out var tag))
                req.Headers.IfNoneMatch.Add(tag);
            else if (DateTimeOffset.TryParseExact(validator, "R", null, System.Globalization.DateTimeStyles.None, out var date))
                req.Headers.IfModifiedSince = date;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(35));
            using var r = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (r.StatusCode == HttpStatusCode.NotModified && validator != null)
                return new(null, validator, null);
            if ((int)r.StatusCode is 301 or 302 or 303 or 307 or 308 && r.Headers.Location is { } location)
            {
                if (uploadPack != null) throw new InvalidDataException("推荐仓库发生跳转。");
                uri = new Uri(uri, location);
                continue;
            }
            if (head && (int)r.StatusCode is 405 or 501) throw new FullCheckRequired();
            if (r.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException("无法获取订阅。", null, r.StatusCode);
            var length = r.Content.Headers.ContentLength;
            if (length > limit) throw new InvalidDataException("订阅内容超过大小限制。");
            string? marker = r.Headers.ETag?.ToString() ?? r.Content.Headers.LastModified?.ToString("R");
            if (head) return new([], marker, length);
            await using var stream = await r.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var data = new MemoryStream();
            var buffer = new byte[65536];
            while (true)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(35));
                int n = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (n == 0) break;
                if (data.Length + n > limit) throw new InvalidDataException("订阅内容超过大小限制。");
                data.Write(buffer, 0, n);
                await budget.Wait(n, ct).ConfigureAwait(false);
            }
            if (length != null && data.Length != length) throw new InvalidDataException("订阅文件不完整。");
            return new(data.ToArray(), marker, length);
        }
        throw new InvalidDataException("订阅地址重定向次数过多。");
    }
}

/// <summary>轻量检查仅取独立摘要或响应头。未提供版本信息的来源需要明确授权完整比较。</summary>
internal sealed class WebCourses(SubscriptionSources http, string url, string? checksum) : IPublicationSource
{
    public string Key => url;
    public bool HasHistory => false;
    public Task<Edition[]> History(string id, Edition current, CancellationToken ct) => Task.FromResult(Array.Empty<Edition>());
    public Task<Edition> Resolve(string id, Edition version, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> IsForward(string id, Edition installed, Edition next, CancellationToken ct) => Task.FromResult(true);

    private async Task<string> Digest(CancellationToken ct)
    {
        var response = await http.Request(checksum!, ct, 4096);
        var match = Regex.Match(Encoding.UTF8.GetString(response.Data!).Trim(), @"\A([a-fA-F0-9]{64})(?:[ \t]+[^\r\n]*)?\z");
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : throw new InvalidDataException("SHA-256 摘要格式错误。");
    }

    public async Task<PublicationIndex> Check(PublicationIndex? cached, CancellationToken ct)
    {
        if (cached?.Items is not [var prior]) throw new FullCheckRequired();
        var version = prior.Version;
        if (checksum != null)
        {
            var hash = await Digest(ct);
            if (hash != version.ContentId) version = new(hash, hash, 0, "", "");
        }
        else
        {
            var head = await http.Request(Key, ct, ManifestFormat.MaxBytes, version.Validator, head: true);
            if (head.Validator == null) throw new FullCheckRequired();
            if (head.Validator != version.Validator)
            {
                var token = ManifestLibrary.Hash(Encoding.UTF8.GetBytes(head.Validator));
                version = new(token, "pending-" + token, head.Length ?? 0, "", "", head.Validator, MetadataOnly: true);
            }
        }
        return new(version.Revision, version.Validator, DateTimeOffset.Now, [prior with { Version = version }]);
    }

    public async Task<RemoteFile> Fetch(string id, Edition? version, CancellationToken ct)
    {
        var expected = checksum == null ? null : version?.ContentId ?? await Digest(ct);
        var result = await http.Request(Key, ct, ManifestFormat.MaxBytes);
        var bytes = result.Data!;
        var hash = ManifestLibrary.Hash(bytes);
        if (expected != null && hash != expected || version?.Validator != null && version.Validator != result.Validator ||
            version is { Validator: null } && version.ContentId != hash)
            throw new InvalidDataException("订阅内容已变化或摘要不匹配，请重新检查。");
        return new(new(hash, hash, bytes.LongLength, "", "", result.Validator), bytes);
    }
}
