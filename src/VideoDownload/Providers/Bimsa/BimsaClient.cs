using System.Text.RegularExpressions;
using VideoDownload.Infrastructure.Network;

namespace VideoDownload.Providers.Bimsa;

public sealed class BimsaClient(ITransferBudget budget, HttpMessageHandler? handler = null) : IDisposable
{
    private const string Playback = "/class/postVideo.php?id=";
    private readonly FixedFileHttp http = new("BIMSA", budget, handler);

    public void Dispose() => http.Dispose();

    internal async Task<(string Title, string Folder)> Lecture(BimsaItem item, CancellationToken ct) =>
        ParsePage(await http.Page(item.Source, ct), item.Id);

    internal async Task<BimsaActivity> Activity(string folder, CancellationToken ct) =>
        BimsaActivity.Parse(folder, await http.Page(BimsaActivity.Source(folder), ct));

    private static (string Title, string Folder) ParsePage(string html, string id)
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
            if (BimsaItem.FromFile(Field("Video"), true) is not { } video || video.Id != id
                || item.TryGetProperty("Video Public", out var access) && access.ToString() != "1")
                throw new InvalidDataException("该讲次没有匹配的公开 MP4 视频。");

            var title = Field("Title");
            if (title == "") title = Field("Activity");
            if (title == "") title = "BIMSA " + id;
            return (Field("Date") is { Length: > 0 } date ? $"{date} {title}" : title, Field("Folder"));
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
            await Lecture(item, ct);
            url = "https://bimsa.net" + Playback + item.FileName;
        }
        return await http.Fetch(url, item.FileName, item.Video ? "下载视频" : "下载课件",
            (mime, prefix) => ValidHeader(item.Extension, mime, prefix.Span), path, progress, ct);
    }
}
