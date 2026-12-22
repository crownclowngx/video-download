using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace VideoDownload.Infrastructure.Network;

/// <summary>仅请求调用方已核对的公开地址，预检探测文件头，下载只接受完整响应。</summary>
internal sealed class FixedFileHttp(string site, ITransferBudget budget, HttpMessageHandler? handler) : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly HttpClient http = new(handler ?? new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = Timeout };

    public void Dispose() => http.Dispose();

    private enum Request { Page, Probe, Download }

    private async Task<T> Read<T>(string url, Request kind,
        Func<HttpContentHeaders, Stream, Task<T>> consume, CancellationToken ct)
    {
        var purpose = kind == Request.Download ? TransferPurpose.Download : TransferPurpose.Metadata;
        using var slot = await budget.Acquire(new Uri(url).IdnHost, ct, purpose);
        var probe = kind == Request.Probe;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.AcceptEncoding.ParseAdd("identity");
        if (probe)
            request.Headers.Range = new(0, 11);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException($"{site} 访客无权访问该资源。");
        if (response.StatusCode != HttpStatusCode.OK && !(probe && response.StatusCode == HttpStatusCode.PartialContent))
            throw new InvalidDataException($"{site} 请求失败（HTTP {(int)response.StatusCode}），请核对资源链接。");
        var headers = response.Content.Headers;
        if (response.StatusCode == HttpStatusCode.PartialContent
            ? headers.ContentRange is not { Unit: "bytes", From: 0, To: 11, Length: > 12 } || headers.ContentLength != 12
            : headers.ContentRange != null)
            throw new InvalidDataException($"{site} 返回的文件区间不完整。");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await consume(headers, stream);
    }

    private async Task<int> Receive(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(Timeout);
        int count = await stream.ReadAsync(buffer, idle.Token);
        if (count > 0)
            await budget.Wait(count, ct);
        return count;
    }

    internal Task<string> Page(string url, CancellationToken ct) =>
        Read(url, Request.Page, async (_, stream) =>
        {
            using var page = new MemoryStream();
            var buffer = new byte[16384];
            int count;
            while ((count = await Receive(stream, buffer, ct)) > 0)
            {
                if (page.Length + count > 4 * 1024 * 1024)
                    throw new InvalidDataException($"{site} 页面过大。");
                page.Write(buffer, 0, count);
            }
            return Encoding.UTF8.GetString(page.GetBuffer(), 0, (int)page.Length);
        }, ct);

    internal async Task<long> Fetch(string url, string fileName, string stage,
        Func<string?, ReadOnlyMemory<byte>, bool> validHeader,
        string? path, IProgress<Transfer>? progress, CancellationToken ct)
    {
        return await Read(url, path == null ? Request.Probe : Request.Download, async (headers, stream) =>
        {
            long length = headers.ContentRange?.Length ?? headers.ContentLength ?? 0;
            var name = headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName;
            if (length <= 12 || name != null && name.Trim('"') != fileName)
                throw new InvalidDataException($"{site} 文件名或长度异常。");

            var buffer = new byte[64 * 1024];
            int start = 0;
            while (start < 12)
            {
                int n = await Receive(stream, buffer.AsMemory(start, 12 - start), ct);
                if (n == 0) throw new InvalidDataException($"{site} 文件头不完整。");
                start += n;
            }
            if (!validHeader(headers.ContentType?.MediaType, buffer.AsMemory(0, start)))
                throw new InvalidDataException($"{site} 响应与原文件格式不符。");
            if (path == null) return length;

            // 只使用同一个完整响应，不拼接旧断点或预检字节。
            await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
            await file.WriteAsync(buffer.AsMemory(0, start), ct);
            progress?.Report(new(stage, start, length, Recovery.Restart));
            var watch = Stopwatch.StartNew();
            long previous = start;
            int count;
            while ((count = await Receive(stream, buffer, ct)) > 0)
            {
                if (count > length - file.Position)
                    throw new InvalidDataException($"{site} 文件超过预期长度。");
                await file.WriteAsync(buffer.AsMemory(0, count), ct);
                if (watch.ElapsedMilliseconds >= 250 || file.Position == length)
                {
                    progress?.Report(new(stage, file.Position, length, Recovery.Restart,
                        (file.Position - previous) / watch.Elapsed.TotalSeconds));
                    previous = file.Position;
                    watch.Restart();
                }
            }
            if (file.Position != length)
                throw new InvalidDataException($"{site} 文件下载不完整。");
            return length;
        }, ct);
    }
}
