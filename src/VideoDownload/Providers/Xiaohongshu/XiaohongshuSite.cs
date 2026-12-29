using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Providers.Vimeo;

namespace VideoDownload.Providers.Xiaohongshu;

public sealed class XiaohongshuSite(XiaohongshuLinks links, XiaohongshuAccount account, IMediaExtractor guest,
    ITransferBudget budget, MediaTools tools, IOutputStorage storage, HttpMessageHandler? handler = null) : ISite, IDisposable
{
    public const string SiteId = "xiaohongshu";
    public string Id => SiteId;
    public string Name => "小红书";
    public bool StableOutputs => true;
    public int? DefaultDownloadLimit => 1;
    public bool Matches(string input) => XiaohongshuLinks.Matches(input);
    public IEnumerable<string> ExtractInputs(string text) => WebInputs.Candidates(text).Select(c => c.Input).Where(Matches);

    private readonly VimeoTransfer transfer = new(budget, handler ?? new PublicMediaHandler(), Allowed);
    private readonly XiaohongshuTransfer primary = new(budget, handler ?? new PublicMediaHandler(), handler == null);
    public void Dispose() { primary.Dispose(); transfer.Dispose(); }

    private static readonly OutputProfile Profile = new("xiaohongshu-vod", Media: new([
        new(MediaMode.VideoAndAudio, Containers: [new("mp4", "MP4", "mp4")])
    ]));
    private const string Unsupported = "这条笔记没有可验证的主播放 MP4、HLS 或 DASH 点播流。";
    private static bool Allowed(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == "https" && uri.UserInfo == ""
        && uri.IsDefaultPort && uri.Fragment == "" && uri.IdnHost.EndsWith(".xhscdn.com", StringComparison.Ordinal);

    private static string Key(ResourceRef file) => file.Site == SiteId && file.Key.StartsWith("v1:video:", StringComparison.Ordinal)
        && XiaohongshuLinks.ValidId(file.Key[9..]) ? file.Key[9..] : throw new InvalidDataException("小红书笔记编号无效。");

    private static int Quality(PlaybackTrack track) => Math.Min(track.Width ?? 0, track.Height ?? 0);

    private async Task<PlaybackItem> Read(string id, Uri page, CancellationToken ct)
    {
        PlaybackItem item;
        try { item = await account.Read(page, guest, ct); }
        catch (ExtractionException e) when (e.Error == ExtractionError.Unsupported)
        {
            throw new InvalidDataException(Unsupported);
        }
        catch (ExtractionException e) when (e.Error is ExtractionError.Challenge or ExtractionError.RateLimited)
        {
            throw new SitePauseRequired(e.Message, e.Error == ExtractionError.Challenge);
        }
        if (item.Id != id || item.State != "not_live" || item.Duration is not (> 0 and <= 86400))
            throw new InvalidDataException("无法核对小红书笔记编号或视频时长。");
        var tracks = item.Tracks.Where(t => !t.Protected && Quality(t) > 0 && t.Video == "h264"
            && t.ManifestAddress == null && Allowed(t.Address)
            && (t.Protocol == "xhs_primary_mp4" && t.Audio == "aac" && t.Bytes is > 12 and <= long.MaxValue / 2
                    && t.Address.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
                || t.Protocol == "m3u8_native" && t.Address.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                || t.Protocol == "http_dash_segments" && t.Address.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(Quality).ToArray();
        if (tracks.Length == 0) throw new InvalidDataException(Unsupported);
        return item with { Tracks = tracks };
    }

    public async Task<Catalog> Resolve(string input, CancellationToken token)
    {
        var (id, page) = await links.Expand(input, token);
        var item = await Read(id, page, token);
        var root = new Node(id, item.Title) {
            File = new(Id, "v1:video:" + id, "视频", "mp4", id, "条笔记", "video") { Profile = Profile }
        };
        return new(Id, item.Title, XiaohongshuLinks.Canonical(id), null, root, id, [id], [new("当前笔记", id)], []);
    }

    private static PlaybackTrack Choose(PlaybackItem item, Options options)
    {
        if (options.Format != "" || options.Media is not { Mode: MediaMode.VideoAndAudio, Container: "mp4",
            Codec: "" or "h264", Audio: "" or "aac", QualityLimit: >= 0, AudioTrack: "", FrameRate: 0,
            Range: "", AudioBitrate: 0, EmbedChapters: false } spec)
            throw new InvalidDataException("该笔记仅支持 MP4 音视频。");
        return item.Tracks.FirstOrDefault(t => spec.QualityLimit == 0 || Quality(t) <= spec.QualityLimit)
            ?? throw new InvalidDataException("没有符合画质上限的点播流，请重新选择。");
    }

    public async Task<Availability> Inspect(Resource file, Options options, CancellationToken token)
    {
        var id = Key(file.Reference);
        for (int attempt = 0; ; attempt++)
        {
            PlaybackItem item;
            try { item = await Read(id, links.Lookup(id), token); }
            catch (InvalidDataException e) { return new(Access.Denied, e.Message); }
            var choices = new MediaAvailability(Qualities: item.Tracks.Select(Quality).Distinct()
                .Select(q => new MediaQualityChoice(q, $"{q}p")).ToArray());
            try
            {
                var track = Choose(item, options);
                if (track.Protocol == "xhs_primary_mp4")
                {
                    await primary.Probe(track, token);
                    return new(Bytes: track.Bytes, Extension: "mp4", Estimated: true, TemporaryBytes: track.Bytes!.Value, Media: choices);
                }
                await transfer.Read(track, item.Duration!.Value, token);
                return new(Extension: "mp4", Media: choices);
            }
            catch (VimeoTransfer.Expired) when (attempt == 0) { token.ThrowIfCancellationRequested(); }
            catch (InvalidDataException e) { return new(Access.Denied, e.Message, Media: choices); }
        }
    }

    public async Task Download(Output output, string work, bool allowRestart, IProgress<Transfer> progress,
        CancellationToken token)
    {
        var id = Key(output.File);
        if (!new MediaContainer("mp4", "mp4").MatchesPath(output.Path))
            throw new InvalidDataException("请重新确认 MP4 成品路径。");
        var media = await tools.Ensure(progress, token);
        var item = await Read(id, links.Lookup(id), token);
        var track = Choose(item, output.Options);
        if (track.Protocol == "xhs_primary_mp4")
        {
            storage.CheckDirectory(work, track.Bytes!.Value * 2);
            var path = await primary.Fetch(item, track, work, allowRestart, async () =>
            {
                var updated = await Read(id, links.Lookup(id), token);
                return (updated, Choose(updated, output.Options));
            }, progress, token);
            var expected = new MediaExpectation(new("mp4", "mp4"), "h264", "aac", track.Width!.Value, track.Height!.Value);
            long seconds = Math.Max(1, (long)Math.Round(item.Duration!.Value));
            progress.Report(new("核对主播放视频", track.Bytes.Value, track.Bytes, Recovery.Step));
            await media.Validate(path, path, output.Options.Media!, seconds, expected, token);
            await media.Mux([path], false, output.Path, output.Options.Media!, seconds, token, expected,
                new(Video: new(0), Audio: new(0)));
            return;
        }
        if (!allowRestart && File.Exists(Path.Combine(work, "primary.mp4")))
            throw new RestartRequired("播放来源已变化，请确认重新下载。");
        bool first = true;
        async Task<Manifest> ResolveManifest()
        {
            if (!first) item = await Read(id, links.Lookup(id), token);
            first = false;
            var next = Choose(item, output.Options);
            if (next.Protocol == "xhs_primary_mp4") throw new RestartRequired("播放来源已变化，请确认重新下载。");
            return await transfer.Read(next, item.Duration!.Value, token);
        }
        var (manifest, files, received) = await transfer.Fetch(SiteId + ":" + id, ResolveManifest, work, allowRestart, progress, token);
        progress.Report(new("封装小红书视频", received, received, Recovery.Step));
        await media.Mux(files, false, output.Path, output.Options.Media!, manifest.Seconds, token,
            new(new("mp4", "mp4"), "h264", "aac", manifest.Width, manifest.Height),
            new(Video: new(0), Audio: new(files.Length - 1)));
    }
}
