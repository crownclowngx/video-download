using VideoDownload.Infrastructure.Media;

namespace VideoDownload.Providers.Vimeo;

// 直接播放器和 SLMath 讲次共用成品策略。入口、身份、讲次复查和配置组仍由各站点决定。
internal static class VimeoVod
{
    public static OutputProfile Profile(string id) => new(id, Media: new([
        new(MediaMode.VideoAndAudio, Containers: [new("mp4", "MP4", "mp4")])
    ]) { QualityLimits = [new(2160, "上限 2160p"), new(1440, "上限 1440p"), new(1080, "上限 1080p"),
        new(720, "上限 720p"), new(540, "上限 540p"), new(360, "上限 360p"), new(240, "上限 240p")] });

    public static async Task Download(string id, Func<Task<Manifest>> resolve, VimeoTransfer transfer,
        MediaTools tools, IOutputStorage storage, Output output, string work, bool allowRestart,
        IProgress<Transfer> progress, CancellationToken token)
    {
        if (!new MediaContainer("mp4", "mp4").MatchesPath(output.Path))
            throw new InvalidDataException("请重新确认 MP4 成品路径。");

        async Task<Manifest> Prepare()
        {
            var plan = await resolve();
            token.ThrowIfCancellationRequested();
            var bytes = plan.EstimatedBytes ?? 0;
            storage.CheckDirectory(work, bytes > long.MaxValue / 2 ? long.MaxValue : bytes * 2);
            return plan;
        }

        var media = await tools.Ensure(progress, token);
        progress.Report(new("正在解析播放地址"));
        var (manifest, files, received) = await transfer.Fetch(id, Prepare, work, allowRestart, progress, token);
        progress.Report(new("封装点播", received, received, Recovery.Step));
        await media.Mux(files, false, output.Path, output.Options.Media!, manifest.Seconds, token,
            new(new("mp4", "mp4"), "h264", "aac", manifest.Width, manifest.Height),
            new(Video: new(0), Audio: new(files.Length - 1)));
    }
}
