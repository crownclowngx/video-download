using System.Net;
using Microsoft.Extensions.DependencyInjection;
using VideoDownload.Infrastructure.Media;

namespace VideoDownload.Providers.Bilibili;

/// <summary>
/// B 站能力统一注册。站点 API 会话由目录、认证及传输共享，公共队列只使用 ISite。
/// </summary>
public static class Registration
{
    public static IServiceCollection AddBilibili(this IServiceCollection services,
        BiliDownloadPolicy? policy = null) =>
        services
            .AddSingleton(_ => new BiliApi(policy ?? BiliDownloadPolicy.Default))
            .AddSingleton<BiliCatalog>()
            .AddSingleton<BiliTransfer>()
            .AddSingleton<IAuthProvider, BiliAuth>()
            .AddSingleton<ISite, BiliSite>();
}

/// <summary>
/// 组合本站的目录、媒体、附件与传输流程。公共接口只接触资源引用和最终输出，
/// 轨道下载、分段顺序、播放地址刷新及合并规则都由本站决定。
/// </summary>
public sealed partial class BiliSite(
    BiliApi api,
    BiliCatalog catalog,
    BiliTransfer transfer,
    MediaTools tools
) : ISite
{
    public string Id => "bili";
    public string Name => "哔哩哔哩";

    public bool Matches(string input) => catalog.Matches(input);

    public IEnumerable<string> ExtractInputs(string text) => BiliUrlParser.Extract(text);

    private static MediaQualityChoice[] Qualities(IEnumerable<int> heights) =>
        heights.Where(h => h > 0).Distinct().OrderDescending()
            .Select(h => new MediaQualityChoice(h, $"最高 {h}p")).ToArray();

    public Task<Catalog> Resolve(string input, CancellationToken token) =>
        catalog.Resolve(input, token);

    /// <summary>
    /// 将用户选择的上限映射到站点的画质参数。返回后仍需验证可用轨道，不假设服务器一定满足请求。
    /// </summary>
    private async Task<PlaybackSource> Play(Part p, MediaOptions o, CancellationToken ct)
    {
        if (p.Source is BiliSource.Replay or BiliSource.ReplaySlice)
            return await ReplayPlayback(p, ct);
        if (p.Source == BiliSource.Interactive)
            await catalog.ValidateGraph(p, ct);
        var quality = o.QualityLimit switch
        {
            360 => 16,
            480 => 32,
            720 => 64,
            1080 => 80,
            2160 => 120,
            _ => 127,
        };
        var args = $"qn={quality}&fnval=4048&fnver=0&fourk=1&";
        var data =
            p.Course
                ? await api.Get("/pugv/player/web/playurl?" + args
                    + $"avid={p.Aid}&cid={p.Cid}&ep_id={p.Ep}&season_id={p.Season}", ct, BiliCatalog.CoursePage(p.Ep))
                : p.Ep == 0
                ? await api.Signed("/x/player/wbi/playurl", args + $"avid={p.Aid}&cid={p.Cid}", ct)
                : await api.Signed(
                    "/pgc/player/web/v2/playurl",
                    args + $"ep_id={p.Ep}&season_id={p.Season}",
                    ct
                );
        var video = data["video_info"] as JsonObject ?? data;
        if (video.S("hls_url") is { Length: > 0 } hls)
        {
            var preview = p.Source == BiliSource.CoursePreview;
            if (preview && !Playback.IsPreview(data) && !Playback.IsPreview(video))
                throw new InvalidOperationException("试看入口已变化，请重新解析课程。");
            Playback.CheckRestrictions(data, preview);
            Playback.CheckRestrictions(data["play_view_business_info"], preview);
            Playback.CheckRestrictions(video, preview);
            return new(Hls: BiliApi.Asset(hls));
        }
        return new(Media: Playback.Parse(data, p));
    }

    /// <summary>
    /// 预检使用当前身份读取候选规格。建议登录不会阻止提交，明确缺少权限则单独报告。
    /// 这里只返回可展示能力与预估大小，不把临时下载地址带进队列。
    /// </summary>
    public async Task<Availability> Inspect(Resource file, Options requested, CancellationToken token)
    {
        var part = Part.Read(file.Key);
        if (!file.Media)
        {
            if (part.Kind == "subtitle")
            {
                var player = await catalog.Player(part, token);
                if (BiliCatalog.Subtitles(player).All(t => BiliCatalog.SubtitleKey(t) != part.Language))
                    return player.Flag("need_login_subtitle") && api.Cookie == ""
                        ? new(Access.Required, "请登录后获取所选字幕。")
                        : new(Access.Denied, "当前账号无法获取所选字幕。");
            }
            return new();
        }
        var info = await InspectMedia(part, requested, token);
        if (info.Access is Access.Allowed or Access.Suggested
            && !Containers.ContainsKey(info.Extension ?? file.Extension))
            return new(Access.Denied, "所选输出格式暂时无法校验，请调整格式。");
        return info;
    }

    // 预检与执行共用本站支持的成品映射。共享工具只核验传入的规则。
    private static readonly Dictionary<string, MediaContainer> Containers =
        new MediaContainer[] {
            new("mp4", "mp4"), new("m4a", "mp4"), new("mkv", "matroska"),
            new("flac", "flac"), new("eac3", "eac3"), new("mp3", "mp3"),
        }.ToDictionary(c => c.Extension, StringComparer.OrdinalIgnoreCase);

    private static MediaContainer ContainerFor(Output output) =>
        Containers.TryGetValue(Path.GetExtension(output.Path).TrimStart('.'), out var container)
            ? container : throw new InvalidOperationException("输出格式无法校验，请重新选择。");

    private async Task<Availability> InspectMedia(Part part, Options requested, CancellationToken token)
    {
        var profile = Profile(part);
        var effective = profile.Effective(requested);
        if (!profile.Supports(effective))
            return new(Access.Denied, "当前媒体不支持所选的输出格式。");
        var options = effective.Media!;
        try
        {
            if (part.Source == BiliSource.Music)
                return await InspectMusic(part, options, token);
            var source = await Play(part, options, token);
            if (source.Hls != null)
                return await InspectHls(source.Hls, part, options, token);
            if (source.Direct != null)
            {
                if (options.Codec != "" || options.Audio != "" || options.AudioTrack != "" || options.Range != ""
                    || options.FrameRate > 0 || options.AudioBitrate > 0 || options.QualityLimit > 0)
                    return new(Access.Denied, "当前直出回放未提供可选规格，请用自动规格。");
                return new(Extension: options.Mode == MediaMode.Audio ? "m4a" : options.Container.ToLowerInvariant());
            }
            var media = source.Media!;
            var suggest =
                api.Cookie == ""
                && options.Mode != MediaMode.Audio
                && (media.LoginQuality || media.VipQuality);
            long? size = null;
            string? extension = profile.Choice(effective)?.Extension;
            bool estimated = false;
            string message = suggest ? media.VipQuality
                ? "访客可直接下载，部分规格需要会员权限。登录后可重新核对。"
                : "访客可直接下载，登录后可重新检查可用画质。"
                : part.Source == BiliSource.CoursePreview ? "仅保存当前授权的试看内容。" : "";
            var access = suggest ? Access.Suggested : Access.Allowed;
            try
            {
                var tracks = media.Select(options);
                size = tracks.All(t => t.Size > 0) ? tracks.Sum(t => t.Size) : null;
                estimated = size.HasValue && tracks.Any(t => t.Estimated);
                if (options.Mode == MediaMode.Audio && media.Segments.Count == 0)
                    extension = Playback.AudioExtension(tracks.Single().Codec);
                if (options.EmbedChapters
                    && BiliAttachments.Chapters(await catalog.Player(part, token)).Count == 0)
                    throw new InvalidOperationException("站点当前未提供可写入的章节。");
            }
            catch (InvalidOperationException e)
            {
                access = Access.Denied;
                message = e.Message;
            }
            return new(
                access,
                message,
                size,
                extension,
                estimated,
                TemporaryBytes: size ?? 0,
                Media: new(
                    Qualities(media.Video.Concat(media.Segments).Select(v => v.Height)),
                    media.Video.Select(t => t.Codec).Distinct().ToArray(),
                    media.AvailableAudio(options).Select(t => t.Codec).Distinct().ToArray(),
                    media.Video.Select(t => t.Range).Distinct().ToArray(),
                    media.Video.Where(t => t.Urls.Length > 0 && t.FrameRate > 0)
                        .Select(t => t.FrameRate).Distinct().OrderDescending().ToArray(),
                    media.AvailableAudio(options).Where(t => t.Bitrate > 0).Select(t => t.Bitrate)
                        .Distinct().OrderDescending().ToArray(),
                    media.AvailableAudio(options).DistinctBy(t => t.Id)
                        .Select(t => new MediaTrackChoice(t.Id, t.Label.Length > 0
                            ? $"{t.Label} · {t.Codec} · {t.Bitrate / 1000m:0.#} kb/s"
                            : $"{t.Codec} · {t.Bitrate / 1000m:0.#} kb/s")).ToArray())
            );
        }
        catch (LoginRequired e)
        {
            return new(Access.Required, e.Message, LoginSite: e.Site);
        }
        catch (InvalidOperationException e)
        {
            return new(Access.Denied, e.Message);
        }
    }

    /// <summary>
    /// 一次调用生成一个最终文件。字幕、封面有独立执行路径，无需下载视频或启动 FFmpeg。
    /// 媒体任务只在实际开始后获取播放地址，防止排队过久导致旧地址失效。
    /// </summary>
    public async Task Download(
        Output output,
        string work,
        bool allowRestart,
        IProgress<Transfer> progress,
        CancellationToken token
    )
    {
        var p = Part.Read(output.File.Key);
        if (p.Kind != "media")
        {
            progress.Report(new("正在保存附件"));
            var asset = await ReadAttachment(p, output.Options, token);
            if (asset.Image != null)
                await File.WriteAllBytesAsync(output.Path, asset.Image, token);
            else
                await File.WriteAllTextAsync(output.Path, asset.Text!, token);
            return;
        }

        var options = output.Options.Media ?? throw new InvalidOperationException("任务缺少媒体规格，请重新选择。");
        var session = await tools.Ensure(progress, token);
        if (p.Source == BiliSource.Music)
        {
            await DownloadMusic(p, output, work, session, allowRestart, progress, token);
            return;
        }
        var chapters = options.EmbedChapters
            ? BiliAttachments.Chapters(await catalog.Player(p, token)) : [];
        if (options.EmbedChapters && chapters.Count == 0)
            throw new InvalidOperationException("所选章节当前不可用，请重新核对输出规格。");
        for (int attempt = 0; ; attempt++)
        {
            progress.Report(new(attempt == 0 ? "正在获取媒体信息" : "正在刷新下载地址"));
            PlaybackSource source;
            try
            {
                source = await Play(p, options, token);
                if (source.Hls != null)
                {
                    await DownloadHls(source.Hls, p, output, work, session, allowRestart, chapters, progress, token);
                    return;
                }
                if (source.Direct != null)
                {
                    await DownloadDirect([source.Direct], p, output, work, session, allowRestart, progress, token,
                        new(ContainerFor(output), AudioCodec: options.Mode == MediaMode.Audio ? "aac" : ""));
                    return;
                }
            }
            catch (HttpRequestException e) when (attempt < api.Policy.AddressRefreshes && Refreshable(e))
            {
                continue;
            }
            var media = source.Media!;
            var tracks = media.Select(options);
            var segmented = media.Segments.Count > 0;
            if (!segmented && options.Mode == MediaMode.Audio
                && "." + Playback.AudioExtension(tracks.Single().Codec) != Path.GetExtension(output.Path))
                throw new InvalidOperationException("可用音轨的输出后缀已变化，请从来源重新确认保存清单。");
            var names = tracks.Select((_, i) => Path.Combine(work, $"track{i}.part")).ToArray();
            // 检查点绑定所选轨道和顺序，分段还记录准确大小。同一地址刷新后可以重新验证旧进度。
            var manifest = string.Join(
                '|',
                tracks.Select(t => t.Id + (segmented ? "-" + t.Size : ""))
            );
            long done = 0;
            try
            {
                for (var i = 0; i < tracks.Count; i++)
                {
                    var t = tracks[i];
                    var label =
                        segmented ? $"下载分段 {i + 1}/{tracks.Count}"
                        : t.Height == 0 ? "下载音频"
                        : "下载视频";
                    long received = 0;
                    var recovery = Recovery.Checking;
                    await transfer.Fetch(
                        t.Urls,
                        names[i],
                        p.Key + "|" + (segmented ? manifest + "|" + i
                            : $"{t.Id}|{t.Width}x{t.PixelHeight}|{t.FrameRate}|{t.Range}"),
                        t.Estimated ? 0 : t.Size,
                        allowRestart,
                        (bytes, total, mode, speed) =>
                        {
                            received = bytes;
                            recovery = mode;
                            var remaining = tracks.Skip(i + 1).ToList();
                            // 当前片段的实际长度优先，后续片段尚未取得长度时使用可用估算，否则报告未知总量。
                            var full = remaining.Any(x => x.Size <= 0)
                                ? null
                                : done + total + remaining.Sum(x => x.Size);
                            progress.Report(
                                new(
                                    label,
                                    done + bytes,
                                    full,
                                    mode == Recovery.Restart && segmented && i > 0
                                        ? Recovery.Segment
                                        : mode,
                                    speed
                                )
                            );
                        },
                        token,
                        waiting: stage => progress.Report(new(stage, done + received, null, recovery))
                    );
                    done += received;
                }
            }
            // 临时地址可能过期，回到播放接口有限刷新。已有片段仍须通过身份和摘要校验。
            catch (HttpRequestException e)
                when (attempt < api.Policy.AddressRefreshes
                    && e.StatusCode
                        is HttpStatusCode.Forbidden
                            or HttpStatusCode.Gone
                            or HttpStatusCode.NotFound
                )
            {
                continue;
            }
            var video = options.Mode == MediaMode.Audio ? null : tracks[0];
            var audio = !segmented && options.Mode != MediaMode.Video ? tracks[^1] : null;
            var expected = new MediaExpectation(ContainerFor(output), ProbeCodec(video?.Codec),
                segmented && options.Mode == MediaMode.Audio ? "aac" : ProbeCodec(audio?.Codec),
                video?.Width ?? 0, video?.PixelHeight ?? 0, options.FrameRate, chapters.Count,
                MaxShortEdge: options.QualityLimit);
            void Verify() => progress.Report(new("正在校验成品", done, done, Recovery.Step));
            if (segmented && tracks.Count == 1 && chapters.Count == 0
                && options.Mode == MediaMode.VideoAndAudio && options.Container == "MP4")
            {
                var direct = false;
                Verify();
                try
                {
                    await session.Validate(names[0], output.Path, options, media.Seconds, expected, token);
                    direct = true;
                }
                catch (InvalidDataException) { }
                if (direct)
                {
                    await using var payload = File.OpenRead(names[0]);
                    await using var destination = File.Create(output.Path);
                    await payload.CopyToAsync(destination, token);
                    return;
                }
            }
            progress.Report(new("正在合并媒体", done, done, Recovery.Step));
            var mapping = new MediaMapping(Audio: new(segmented ? 0 : names.Length - 1));
            await session.Mux(names, segmented, output.Path, options, media.Seconds, token, expected, mapping, chapters, Verify);
            return;
        }
    }

    private static string ProbeCodec(string? codec) => codec switch
    {
        "AVC" => "h264", "HEVC" => "hevc", "AV1" => "av1", "AAC" => "aac", "FLAC" => "flac",
        "E-AC-3" => "eac3", "MP3" => "mp3", _ => "",
    };

    /// <summary>
    /// 将站点字幕秒数转换为 SRT 的小时、分钟、秒和毫秒，使用固定小数点规则，避免受系统区域影响。
    /// </summary>
    public static string Srt(string json) => BiliAttachments.Subtitle(json, "srt");
}
