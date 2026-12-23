using System.Net;
using System.Net.Http.Headers;
using System.Text;
using VideoDownload.Infrastructure.Network;

namespace VideoDownload.Providers.NetEase;

/// <summary>账号只用于站点 API。媒体请求不带身份，逐跳检查地址，响应读取纳入共享预算。</summary>
public sealed class CourseHttp(ITransferBudget budget, HttpMessageHandler? handler = null) : IDisposable
{
    private readonly HttpClient client = new(handler ?? new SocketsHttpHandler
    {
        UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });

    public void Dispose() => client.Dispose();
    internal ITransferBudget Budget => budget;

    internal static Uri Asset(Uri uri)
    {
        var host = uri.IdnHost;
        if (!uri.IsDefaultPort || uri.UserInfo.Length > 0 || uri.Scheme is not ("http" or "https")
            || !new[] { ".163.com", ".126.net", ".127.net", ".netease.com" }
                .Any(suffix => host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("媒体来源域名不受支持。");
        return uri.Scheme == "https" ? uri : new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri;
    }

    internal Task<string> Text(Uri uri, Uri referer, CookieContainer jar, HttpContent? body, CancellationToken ct,
        Action? sessionChanged = null) =>
        Read(uri, referer, jar, body, null, null, async response =>
        {
            response.EnsureSuccessStatusCode();
            if (response.Headers.Contains("Set-Cookie"))
                sessionChanged?.Invoke();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var memory = new MemoryStream();
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[32768];
            int n;
            while ((n = await stream.ReadAsync(buffer, timeout.Token)) > 0)
            {
                await budget.Wait(n, ct);
                if (memory.Length + n > 12 * 1024 * 1024)
                    throw new InvalidDataException("课程响应过大。");
                memory.Write(buffer, 0, n);
            }
            return Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
        }, ct, TransferPurpose.Metadata);

    internal async Task<T> Read<T>(Uri uri, Uri referer, CookieContainer? jar, HttpContent? body,
        RangeHeaderValue? range, string? etag, Func<HttpResponseMessage, Task<T>> consume, CancellationToken ct,
        TransferPurpose purpose = TransferPurpose.Download)
    {
        for (int hop = 0; hop < 5; hop++)
        {
            if (jar == null)
                uri = Asset(uri);
            using var slot = await budget.Acquire(uri.IdnHost, ct, purpose);
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, uri) { Content = body };
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            request.Headers.Referrer = referer;
            if (jar?.GetCookieHeader(uri) is { Length: > 0 } cookies)
                request.Headers.Add("Cookie", cookies);
            if (range != null)
            {
                request.Headers.Range = range;
                request.Headers.AcceptEncoding.ParseAdd("identity");
                if (etag != null)
                    request.Headers.IfRange = new(new EntityTagHeaderValue(etag));
            }
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } next)
            {
                if (jar != null)
                    throw new InvalidDataException("课程接口发生跳转，请检查登录状态或课程地址。");
                uri = new Uri(uri, next);
                continue;
            }
            if (jar != null && response.Headers.TryGetValues("Set-Cookie", out var updates))
                foreach (var update in updates)
                    try { jar.SetCookies(uri, update); } catch (CookieException) { }
            return await consume(response);
        }
        throw new InvalidDataException("媒体地址跳转次数过多。");
    }
}
