using System.Text;

namespace VideoDownload.Providers.Bilibili;

public sealed partial class BiliSite
{
    /// <summary>
    /// 用当前账号和当前文件配置取回预览内容。与下载共用转换与校验，结果留在内存供选择页展示。
    /// </summary>
    public async Task<FilePreview?> Preview(Resource file, Options options, CancellationToken token) =>
        file.Previewable ? await ReadAttachment(Part.Read(file.Key), options, token) : null;

    /// <summary>
    /// 根据必需的站点资源引用重新定位一份附件。字幕按稳定轨道查询地址，
    /// 简介与元数据从当前目录响应提取，图片保留原始字节。
    /// 返回的文本或图片可供预览，也可由单文件下载任务写入暂存位置。
    /// </summary>
    private async Task<FilePreview> ReadAttachment(Part part, Options options, CancellationToken ct)
    {
        if (part.Kind == "interactive-path")
        {
            await catalog.ValidateGraph(part, ct);
            return new(JsonSerializer.Serialize(new { aid = part.Aid, graph_version = part.Context,
                cids = part.Language.Split(',').Select(long.Parse).ToArray() }));
        }
        if (part.Kind == "lyrics" || part.Kind is "metadata" or "description"
            && part.Source is BiliSource.Course or BiliSource.CoursePreview or BiliSource.Music
                or BiliSource.Replay or BiliSource.ReplaySlice)
            return await ExtendedAttachment(part, ct);
        switch (part.Kind)
        {
            case "subtitle":
            {
                var player = await catalog.Player(part, ct);
                var track = BiliCatalog.Subtitles(player).FirstOrDefault(t => BiliCatalog.SubtitleKey(t) == part.Language);
                if (track == null && player.Flag("need_login_subtitle") && api.Cookie == "")
                    throw new LoginRequired("请登录后获取所选字幕。");
                if (track == null)
                    throw new InvalidOperationException("所选字幕当前不可用。");
                var bytes = await ReadAsset(BiliApi.Asset(track.S("subtitle_url")), ct);
                return new(BiliAttachments.Subtitle(Decode(bytes), options.Format));
            }
            case "cover":
            {
                var bytes = await ReadAsset(BiliApi.Asset(part.Language), ct);
                if (!IsImage(bytes))
                    throw new InvalidDataException("站点未返回有效的封面图片。");
                return new(Image: bytes);
            }
            case "danmaku":
            {
                var bytes = await ReadAsset(new Uri($"https://api.bilibili.com/x/v1/dm/list.so?oid={part.Cid}"), ct);
                return new(BiliAttachments.Danmaku(Decode(bytes), options.Format));
            }
            case "chapters":
            {
                var chapters = BiliAttachments.Chapters(await catalog.Player(part, ct));
                if (chapters.Count == 0)
                    throw new InvalidOperationException("站点当前未提供章节。");
                return new(BiliAttachments.ChapterText(chapters));
            }
            case "description":
            case "metadata":
            {
                var data = part.Ep > 0
                    ? await api.Get($"/pgc/view/web/season?ep_id={part.Ep}", ct)
                    : await catalog.View("aid=" + part.Aid, ct);
                var description = data.S(part.Ep > 0 ? "evaluate" : "desc");
                if (part.Kind == "description")
                {
                    if (string.IsNullOrWhiteSpace(description))
                        throw new InvalidOperationException("站点当前未提供简介。");
                    return new(description.Trim() + Environment.NewLine);
                }
                var title = data.S("title");
                var pages = part.Ep > 0
                    ? data.Rows("episodes").Concat(data.Rows("section").SelectMany(s => s.Rows("episodes")))
                    : data.Rows("pages");
                var page = pages.FirstOrDefault(p => p.N("cid") == part.Cid);
                var source = part.Ep > 0 ? $"https://www.bilibili.com/bangumi/play/ep{part.Ep}"
                    : $"https://www.bilibili.com/video/av{part.Aid}"
                        + (page.N("page") is > 0 and var number ? "?p=" + number : "");
                return new(new JsonObject
                {
                    ["source"] = source,
                    ["title"] = title,
                    ["part"] = page.S(part.Ep > 0 ? "long_title" : "part"),
                    ["description"] = description,
                    ["duration_seconds"] = part.Seconds,
                    ["aid"] = part.Aid,
                    ["cid"] = part.Cid,
                }.ToJsonString());
            }
            default:
                throw new InvalidOperationException("此附件类型无法交付。");
        }
    }

    /// <summary>
    /// 在同一个超时预算内读取附件响应头和正文。流式限制大小，覆盖服务端没有声明长度的情形。
    /// uri 由本站接口地址或已校验的资源 URL 构成。
    /// </summary>
    private async Task<byte[]> ReadAsset(Uri uri, CancellationToken ct) =>
        (await ReadAssetResponse(uri, ct)).Bytes;

    private async Task<(byte[] Bytes, Uri FinalUri)> ReadAssetResponse(Uri uri, CancellationToken ct,
        bool redirects = false, int hops = 0)
    {
        const int limit = 16 * 1024 * 1024;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        using var response = await api.Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (redirects && (int)response.StatusCode is >= 300 and < 400)
        {
            if (hops >= 4 || response.Headers.Location == null)
                throw new InvalidOperationException("媒体清单重定向无效。");
            var next = BiliApi.Asset(new Uri(uri, response.Headers.Location).AbsoluteUri);
            return await ReadAssetResponse(next, deadline.Token, redirects, hops + 1);
        }
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var bytes = new MemoryStream();
        var buffer = new byte[32768];
        int read;
        while ((read = await stream.ReadAsync(buffer, deadline.Token)) > 0)
        {
            if (bytes.Length + read > limit)
                throw new InvalidDataException("站点返回的附件超过大小限制。");
            bytes.Write(buffer, 0, read);
        }
        return (bytes.ToArray(), uri);
    }

    private async Task<FilePreview> ExtendedAttachment(Part part, CancellationToken ct)
    {
        var data = part.Course ? await catalog.CourseInfo(part.Ep, true, ct)
            : part.Source == BiliSource.Music ? await catalog.MusicInfo(part.Aid, ct)
            : await catalog.ReplayInfo(part, ct);
        if (part.Kind == "lyrics")
        {
            var url = data.S("lyric");
            if (url.Length == 0)
                throw new InvalidOperationException("曲目当前未提供歌词。");
            var lyric = Decode(await ReadLyric(BiliApi.Asset(url), ct));
            if (string.IsNullOrWhiteSpace(lyric) || lyric.TrimStart().StartsWith('<'))
                throw new InvalidOperationException("站点未返回可用的歌词。");
            return new(lyric);
        }
        var description = part.Course ? data.S("subtitle") : data.S("intro");
        if (part.Kind == "description")
        {
            if (string.IsNullOrWhiteSpace(description))
                throw new InvalidOperationException("站点当前未提供简介。");
            return new(description);
        }
        var lesson = part.Course ? BiliCatalog.Lessons(data).FirstOrDefault(row => row.N("id") == part.Ep) : null;
        return new(new JsonObject
        {
            ["title"] = lesson?.S("title") ?? data.S("title"),
            ["description"] = description,
            ["duration_seconds"] = part.Seconds,
            ["source"] = part.Course ? BiliCatalog.CoursePage(part.Ep).AbsoluteUri
                : part.Source == BiliSource.Music ? BiliCatalog.MusicPage(part.Aid).AbsoluteUri
                : part.Source == BiliSource.Replay ? "https://live.bilibili.com/record/" + part.Context : null,
            ["start_time"] = part.Source == BiliSource.ReplaySlice ? part.Cid : null,
            ["end_time"] = part.Source == BiliSource.ReplaySlice ? part.Ep : null,
        }.ToJsonString());
    }

    private async Task<byte[]> ReadLyric(Uri source, CancellationToken ct)
    {
        var hosts = source.Host is "i0.hdslb.com" or "i1.hdslb.com" or "i2.hdslb.com"
            ? new[] { source.Host, "i0.hdslb.com", "i1.hdslb.com", "i2.hdslb.com" }.Distinct().ToArray()
            : [source.Host];
        foreach (var host in hosts)
        {
            var address = new UriBuilder(source) { Host = host }.Uri;
            try
            {
                return (await ReadAssetResponse(address, ct, redirects: true)).Bytes;
            }
            catch (HttpRequestException e) when (host != hosts[^1] && (e.StatusCode == null
                || e.StatusCode is System.Net.HttpStatusCode.NotFound or >= System.Net.HttpStatusCode.InternalServerError))
            { }
        }
        throw new InvalidOperationException("歌词资源暂不可用。");
    }

    /// <summary>按 UTF-8 读取站点文字响应，识别开头的字节顺序标记。</summary>
    private static string Decode(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>识别支持的封面图片文件签名，防止保存站点错误响应。</summary>
    private static bool IsImage(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith(new byte[] { 0xff, 0xd8, 0xff })
        || bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a })
        || bytes.Length >= 12 && (
            bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8)
            || bytes[4..12].SequenceEqual("ftypavif"u8)
            || bytes[4..12].SequenceEqual("ftypavis"u8));
}
