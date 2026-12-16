using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;

namespace VideoDownload.Providers.Bilibili;

/// <summary>
/// B 站能力统一注册。站点 API 会话由目录、认证及传输共享，公共队列只使用 ISite。
/// </summary>
public static class Registration
{
    public static IServiceCollection AddBilibili(this IServiceCollection services) =>
        services
            .AddSingleton<BiliApi>()
            .AddSingleton<BiliCatalog>()
            .AddSingleton<BiliTransfer>()
            .AddSingleton<IAuthProvider, BiliAuth>()
            .AddSingleton<ISite, BiliSite>();
}

/// <summary>
/// 组合本站的目录、媒体、附件与传输流程。公共接口只接触资源引用和最终输出，
/// 轨道下载、分段顺序、播放地址刷新及合并规则都由本站决定。
/// </summary>
public sealed class BiliSite(
    BiliApi api,
    BiliCatalog catalog,
    BiliTransfer transfer,
    MediaTools tools
) : ISite
{
    public string Id => "bili";
    public string Name => "哔哩哔哩";

    public bool Matches(string input) => catalog.Matches(input);

    public Task<Catalog> Resolve(string input, CancellationToken token) =>
        catalog.Resolve(input, token);

    /// <summary>
    /// 将用户选择的上限映射到站点的画质参数。返回后仍需验证可用轨道，不假设服务器一定满足请求。
    /// </summary>
    private async Task<Playback> Play(Part p, Options o, CancellationToken ct)
    {
        var quality = o.MaxHeight switch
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
            p.Ep == 0
                ? await api.Signed("/x/player/wbi/playurl", args + $"avid={p.Aid}&cid={p.Cid}", ct)
                : await api.Signed(
                    "/pgc/player/web/v2/playurl",
                    args + $"ep_id={p.Ep}&season_id={p.Season}",
                    ct
                );
        return Playback.Parse(data, p);
    }

    /// <summary>
    /// 预检使用当前身份读取候选规格。建议登录不会阻止提交，明确缺少权限则单独报告。
    /// 这里只返回可展示能力与预估大小，不把临时下载地址带进队列。
    /// </summary>
    public async Task<Availability> Inspect(Resource file, Options options, CancellationToken token)
    {
        if (!file.Media)
            return new();
        var profile = BiliCatalog.VideoProfile;
        options = profile.Effective(options);
        if (!profile.Supports(options))
            return new(Access.Denied, "当前媒体不支持所选的输出格式。");
        try
        {
            var media = await Play(Part.Read(file.Key), options, token);
            var height = media.Video.Select(v => v.Height).DefaultIfEmpty().Max();
            var suggest =
                api.Cookie == ""
                && options.Mode != MediaMode.Audio
                && (media.More || height is > 0 and < 1080 && options.MaxHeight == 0);
            long size = 0;
            string message = suggest ? "访客可直接下载，登录后可重新检查可用画质。" : "";
            var access = suggest ? Access.Suggested : Access.Allowed;
            try
            {
                size = media.Select(options).Sum(t => t.Size);
            }
            catch (InvalidOperationException e)
            {
                access = Access.Denied;
                message = e.Message;
            }
            return new(
                access,
                message,
                size > 0 ? size : null,
                media.Video.Concat(media.Segments).Select(v => v.Height).Distinct().ToArray(),
                media.Video.Select(t => t.Codec).Distinct().ToArray(),
                media.Audio.Select(t => t.Codec).Distinct().ToArray(),
                media.Video.Select(t => t.Range).Distinct().ToArray(),
                profile.Choice(options)!.Extension
            );
        }
        catch (LoginRequired e)
        {
            return new(Access.Required, e.Message);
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
        var file = output.File;
        var p = Part.Read(file.Key);
        if (p.Kind == "srt")
        {
            progress.Report(new("正在保存字幕"));
            var tracks = await catalog.Subtitles(p, token);
            var track =
                tracks.FirstOrDefault(t => t.S("lan") == p.Language)
                ?? throw new InvalidOperationException("所选字幕当前不可用。");
            var body = await api.Client.GetStringAsync(
                BiliApi.Asset(track.S("subtitle_url")),
                token
            );
            await File.WriteAllTextAsync(output.Path, Srt(body), token);
            return;
        }
        if (p.Kind == "cover")
        {
            progress.Report(new("正在保存封面"));
            var image = await api.Client.GetByteArrayAsync(BiliApi.Asset(p.Language), token);
            if (image.Length < 64 || image[0] == '<')
                throw new InvalidDataException("封面数据异常。");
            await File.WriteAllBytesAsync(output.Path, image, token);
            return;
        }

        var session = await tools.Ensure(progress, token);
        for (int attempt = 0; ; attempt++)
        {
            progress.Report(new(attempt == 0 ? "正在获取媒体信息" : "正在刷新下载地址"));
            var media = await Play(p, output.Options, token);
            var tracks = media.Select(output.Options);
            var segmented = media.Segments.Count > 0;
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
                    await transfer.Fetch(
                        t.Urls,
                        names[i],
                        p.Key + "|" + manifest + "|" + i,
                        segmented ? t.Size : 0,
                        allowRestart,
                        (bytes, total, mode, speed) =>
                        {
                            received = bytes;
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
                        token
                    );
                    done += received;
                }
            }
            // 临时地址可能过期，回到播放接口刷新一次。已有片段仍须通过身份和摘要校验。
            catch (HttpRequestException e)
                when (attempt == 0
                    && e.StatusCode
                        is HttpStatusCode.Forbidden
                            or HttpStatusCode.Gone
                            or HttpStatusCode.NotFound
                )
            {
                continue;
            }
            progress.Report(new("正在合并与校验", done, done, Recovery.Step));
            await session.Mux(names, segmented, output.Path, output.Options, media.Seconds, token);
            return;
        }
    }

    /// <summary>
    /// 将站点字幕秒数转换为 SRT 的小时、分钟、秒和毫秒，使用固定小数点规则，避免受系统区域影响。
    /// </summary>
    public static string Srt(string json)
    {
        static string Time(JsonObject line, string key)
        {
            var time = TimeSpan.FromSeconds(
                double.Parse(line.S(key), CultureInfo.InvariantCulture)
            );
            return $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00},{time.Milliseconds:000}";
        }
        var text = new StringBuilder();
        int index = 0;
        foreach (var line in JsonNode.Parse(json).Rows("body"))
            text.AppendLine((++index).ToString())
                .AppendLine($"{Time(line, "from")} --> {Time(line, "to")}")
                .AppendLine(line.S("content"))
                .AppendLine();
        if (index == 0)
            throw new InvalidDataException("字幕内容为空。");
        return text.ToString();
    }
}
