using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using VideoDownload.Infrastructure.Network;

namespace VideoDownload.Providers.Bimsa;

public sealed class BimsaClient(ITransferBudget budget, HttpMessageHandler? handler = null) : IDisposable
{
    private const string Playback = "/class/postVideo.php?id=";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly HttpClient http = new(handler ?? new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = Timeout };

    public void Dispose() => http.Dispose();

    // 仅请求已核对的官网路径，不跟随页面外链或重定向。
    private async Task<T> Read<T>(string url, bool probe,
        Func<HttpContentHeaders, Stream, Task<T>> consume, CancellationToken ct)
    {
        using var slot = await budget.Acquire("bimsa.net", ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.AcceptEncoding.ParseAdd("identity");
        if (probe)
            request.Headers.Range = new(0, 11);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("BIMSA 访客无权访问该资源。");
        if (response.StatusCode != HttpStatusCode.OK && !(probe && response.StatusCode == HttpStatusCode.PartialContent))
            throw new InvalidDataException($"BIMSA 请求失败（HTTP {(int)response.StatusCode}），请核对资源链接。");
        var headers = response.Content.Headers;
        if (response.StatusCode == HttpStatusCode.PartialContent
            ? headers.ContentRange is not { Unit: "bytes", From: 0, To: 11, Length: > 12 } || headers.ContentLength != 12
            : headers.ContentRange != null)
            throw new InvalidDataException("BIMSA 返回的文件区间不完整。");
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

    internal async Task<string> Title(BimsaItem item, CancellationToken ct) =>
        ParsePage(await Page(item.Source, ct), item.Id);

    internal async Task<BimsaActivity> Activity(string folder, CancellationToken ct) =>
        BimsaActivity.Parse(folder, await Page(BimsaActivity.Source(folder), ct));

    private Task<string> Page(string url, CancellationToken ct) =>
        Read(url, false, async (_, stream) =>
        {
            using var page = new MemoryStream();
            var buffer = new byte[16384];
            int count;
            while ((count = await Receive(stream, buffer, ct)) > 0)
            {
                if (page.Length + count > 4 * 1024 * 1024)
                    throw new InvalidDataException("BIMSA 页面过大。");
                page.Write(buffer, 0, count);
            }
            return Encoding.UTF8.GetString(page.GetBuffer(), 0, (int)page.Length);
        }, ct);

    private static string ParsePage(string html, string id)
    {
        // 播放器把同一活动的其他讲次也放在 list 中，只接受与当前 cid 同时匹配的那一项。
        var current = Regex.Match(html, @"(?m)^[ \t]*cid\s*=\s*([0-9]+)\s*;");
        var list = Regex.Match(html, @"(?m)^[ \t]*list\s*=\s*(\[.*\])\s*;");
        var source = Regex.Match(html, @"(?m)^[ \t]*source\.src\s*=\s*""([^""]+)""\s*\+\s*ido\s*;");
        if (current.Groups[1].Value != id || !list.Success || source.Groups[1].Value != Playback)
            throw new InvalidDataException("未找到 BIMSA 公开 MP4 播放源，页面或播放方式可能已变化。");

        try
        {
            using var data = JsonDocument.Parse(list.Groups[1].Value);
            var items = data.RootElement.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object
                && x.TryGetProperty("ID", out var key) && key.ToString() == id).Take(2).ToArray();
            if (items.Length != 1)
                throw new InvalidDataException("无法唯一定位 BIMSA 讲次。");
            var item = items[0];
            string Field(string name) => item.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";
            if (Field("Video") != id + ".mp4"
                || item.TryGetProperty("Video Public", out var access) && access.ToString() != "1")
                throw new InvalidDataException("该讲次没有匹配的公开 MP4 视频。");

            var title = Field("Title");
            if (title == "") title = Field("Activity");
            if (title == "") title = "BIMSA " + id;
            return Field("Date") is { Length: > 0 } date ? $"{date} {title}" : title;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("无法读取 BIMSA 播放页的讲次信息。");
        }
    }

    private static bool ValidHeader(string extension, string? mime, ReadOnlySpan<byte> prefix) => extension switch
    {
        "mp4" => mime is ("video/*" or "video/mp4") && prefix.Slice(4, 4).SequenceEqual("ftyp"u8),
        "pdf" => mime is ("application/pdf" or "application/octet-stream") && prefix.StartsWith("%PDF-"u8),
        "pptx" => mime is ("application/vnd.openxmlformats-officedocument.presentationml.presentation"
            or "application/octet-stream" or "application/zip") && prefix.StartsWith("PK\x03\x04"u8),
        _ => false
    };

    internal async Task<long> Fetch(BimsaItem item, string? path, IProgress<Transfer>? progress, CancellationToken ct)
    {
        var url = item.Source;
        if (item.Video)
        {
            await Title(item, ct);
            url = "https://bimsa.net" + Playback + item.FileName;
        }
        return await Read(url, path == null, async (headers, stream) =>
        {
            long length = headers.ContentRange?.Length ?? headers.ContentLength ?? 0;
            var name = headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName;
            if (length <= 12 || name != null && name.Trim('"') != item.FileName)
                throw new InvalidDataException("BIMSA 文件名或长度异常。");

            var buffer = new byte[64 * 1024];
            int start = 0;
            while (start < 12)
            {
                int n = await Receive(stream, buffer.AsMemory(start, 12 - start), ct);
                if (n == 0) throw new InvalidDataException("BIMSA 文件头不完整。");
                start += n;
            }
            if (!ValidHeader(item.Extension, headers.ContentType?.MediaType, buffer.AsSpan(0, start)))
                throw new InvalidDataException("BIMSA 响应与原文件格式不符。");
            if (path == null) return length;

            // 只使用同一个完整响应，不拼接旧断点或预检字节。
            var stage = item.Video ? "下载视频" : "下载课件";
            await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
            await file.WriteAsync(buffer.AsMemory(0, start), ct);
            progress?.Report(new(stage, start, length, Recovery.Restart));
            var watch = Stopwatch.StartNew();
            long previous = start;
            int count;
            while ((count = await Receive(stream, buffer, ct)) > 0)
            {
                if (count > length - file.Position)
                    throw new InvalidDataException("BIMSA 文件超过预期长度。");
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
                throw new InvalidDataException("BIMSA 文件下载不完整。");
            return length;
        }, ct);
    }
}
