using System.IO.Compression;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace VideoDownload.Infrastructure.Media;

/// <summary>输入及该类型内的轨道均从零编号。有序分段拼接后视为一个输入。</summary>
public readonly record struct MediaStream(int Input, int Track = 0);

/// <summary>调用方明确指定轨道。单文件的默认映射取首个视频轨和首个音频轨。</summary>
public readonly record struct MediaMapping(MediaStream Video = default, MediaStream Audio = default);

/// <summary>供媒体封装使用的章节标记。起止值是从作品开始计算的毫秒数。</summary>
public record MediaChapter(long StartMs, long EndMs, string Title);

/// <summary>策略声明的成品后缀与 FFprobe 格式名。格式名与编码分别核验。</summary>
public sealed record MediaContainer(string Extension, string ProbeFormat)
{
    public bool MatchesPath(string path) => OutputProfile.ValidExtension(Extension)
        && string.Equals(Path.GetExtension(path), "." + Extension, StringComparison.OrdinalIgnoreCase);

    internal bool MatchesFormat(string formats, string brand) =>
        !string.IsNullOrWhiteSpace(ProbeFormat) && formats.Split(',').Contains(ProbeFormat)
        // FFprobe 对 MOV 和 MP4 报告相同的格式别名，不能接受 QuickTime 品牌的 MP4。
        && (ProbeFormat != "mp4" || brand.Trim() != "qt");
}

/// <summary>
/// 适配器对成品的额外要求。编码采用 FFprobe 的稳定名称。空编码和零尺寸、帧率表示来源未声明精确值，
/// 通用校验仍检查容器、文件大小、轨道数量和任何可获得的预期时长。
/// </summary>
public record MediaExpectation(
    MediaContainer Container,
    string VideoCodec = "", string AudioCodec = "", int Width = 0, int Height = 0,
    decimal FrameRate = 0, int Chapters = 0, int MaxShortEdge = 0);

/// <summary>
/// 媒体工具只处理本地输入，不接触平台 Cookie 或 CDN 地址。
/// 优先使用手动指定的目录，其次是应用旁的 tool。Windows 缺少工具时安装到用户目录。
/// </summary>
public sealed class MediaTools(LocalData data, Workspace workspace, int parallelism = 1)
{
    // 升级时同时核对版本、来源和摘要。运行时不从下载源读取摘要作为信任依据。
    private const string Version = "8.1.2";
    private const string Hash = "db580001caa24ac104c8cb856cd113a87b0a443f7bdf47d8c12b1d740584a2ec";
    private readonly SemaphoreSlim gate = new(1);
    private readonly SemaphoreSlim processing = new(parallelism, parallelism);
    private readonly HashSet<string> checkedTools = new(StringComparer.OrdinalIgnoreCase);

    internal static string Tool(string directory, string name) =>
        Path.Combine(directory, OperatingSystem.IsWindows() ? name + ".exe" : name);

    public static bool HasPair(string directory) =>
        Path.IsPathFullyQualified(directory)
        && File.Exists(Tool(directory, "ffmpeg"))
        && File.Exists(Tool(directory, "ffprobe"));

    private string AutomaticDirectory()
    {
        var portable = Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg");
        if (HasPair(portable))
            return portable;
        var bundled = Path.Combine(AppContext.BaseDirectory, "tool");
        if (HasPair(bundled))
            return bundled;
        return OperatingSystem.IsWindows() ? data.Location($"tools/{Version}") : "";
    }

    public string CurrentDirectory => workspace.Data.MediaToolDirectory ?? AutomaticDirectory();

    // 设置页仅读取本机已有工具，打开页面不会触发下载。
    public async Task<(string Ffmpeg, string Ffprobe)> Versions(string directory, CancellationToken ct)
    {
        var session = new MediaSession(directory, processing);
        async Task<string> Probe(string name)
        {
            var output = await session.Run(name, ["-version"], ct);
            if (!output.StartsWith(name + " version ", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            return output.Split(' ')[2].Split('-')[0];
        }
        return (await Probe("ffmpeg"), await Probe("ffprobe"));
    }

    /// <summary>
    /// 多个下载任务可能同时首次用到工具。进入互斥区后再检查两个程序是否齐备，避免重复安装。
    /// </summary>
    public async Task<MediaSession> Ensure(IProgress<Transfer> progress, CancellationToken ct)
    {
        // 同一文件的合并和校验使用同一对工具。切换设置只影响后续启动的文件。
        var custom = workspace.Data.MediaToolDirectory;
        var directory = custom ?? AutomaticDirectory();
        var session = new MediaSession(directory, processing);
        await gate.WaitAsync(ct);
        try
        {
            if (custom != null && !HasPair(custom))
                throw new InvalidOperationException(
                    "指定的 FFmpeg 目录缺少 ffmpeg 或 ffprobe，请在设置中更换目录或恢复自动查找。");
            if (HasPair(directory) || !OperatingSystem.IsWindows())
            {
                await CheckTools(session, directory, ct);
                return session;
            }
            progress.Report(new("正在安装媒体工具…"));
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(8) };
            var dir = Directory.CreateDirectory(directory);
            var temp = Path.Combine(dir.FullName, "package.zip");
            try
            {
                await using (var zip = File.Create(temp))
                {
                    await using var stream = await http.GetStreamAsync(
                        $"https://github.com/GyanD/codexffmpeg/releases/download/{Version}/ffmpeg-{Version}-essentials_build.zip",
                        ct
                    );
                    await stream.CopyToAsync(zip, ct);
                    zip.Position = 0;
                    if (Convert.ToHexStringLower(await SHA256.HashDataAsync(zip, ct)) != Hash)
                        throw new InvalidDataException("媒体工具校验失败。");
                }
                // 仅提取明确列出的程序，忽略压缩包提供的目录路径。先写临时文件再替换。
                using var package = ZipFile.OpenRead(temp);
                foreach (var name in new[] { "ffprobe", "ffmpeg" })
                {
                    var path = Tool(directory, name);
                    package
                        .Entries.Single(e => e.Name == name + ".exe")
                        .ExtractToFile(path + ".new", true);
                    File.Move(path + ".new", path, true);
                }
                await CheckTools(session, directory, ct);
                return session;
            }
            finally
            {
                File.Delete(temp);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 分别执行两个程序的版本命令。同一目录与文件时间戳的结果可在当前应用实例中复用。
    /// 安装或切换工具后会重新核对，启动失败由队列报告并保留已有媒体输入。
    /// </summary>
    private async Task CheckTools(MediaSession session, string directory, CancellationToken ct)
    {
        string[] tools = ["ffmpeg", "ffprobe"];
        var identity = directory + string.Concat(tools.Select(t =>
            "|" + File.GetLastWriteTimeUtc(Tool(directory, t)).Ticks));
        if (checkedTools.Contains(identity))
            return;
        foreach (var tool in tools)
        {
            var version = await session.Run(tool, ["-version"], ct);
            if (!version.StartsWith(tool + " version ", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"无法识别 {tool} 版本，请检查媒体工具目录。");
        }
        checkedTools.Add(identity);
    }
}

/// <summary>
/// 一份媒体文件使用的 FFmpeg 和 FFprobe 工具会话。构造时固定工具目录，
/// 封装、直接保存前校验和最终验证均可使用同一对工具。
/// </summary>
public sealed class MediaSession
{
    private readonly string directory;
    private readonly SemaphoreSlim processing;

    public MediaSession(string directory) : this(directory, new SemaphoreSlim(1, 1)) { }

    internal MediaSession(string directory, SemaphoreSlim processing)
    {
        this.directory = directory;
        this.processing = processing;
    }

    /// <summary>
    /// ArgumentList 分隔每个参数，文件名中的空格无需拼接命令行。
    /// 同时读取输出和错误管道，避免进程写满管道后阻塞。取消时等待子进程释放文件句柄。
    /// </summary>
    internal async Task<string> Run(string name, List<string> args, CancellationToken ct)
    {
        await processing.WaitAsync(ct);
        try
        {
            return await RunProcess(name, args, ct);
        }
        finally
        {
            processing.Release();
        }
    }

    private async Task<string> RunProcess(string name, List<string> args, CancellationToken ct)
    {
        var info = new ProcessStartInfo(MediaTools.Tool(directory, name))
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("无法启动媒体工具。");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(true);
            await process.WaitForExitAsync();
            throw;
        }
        if (process.ExitCode != 0)
            throw new InvalidDataException(
                $"媒体处理失败 · {(await errors).Trim().Split('\n').LastOrDefault()}"
            );
        return await output;
    }

    /// <summary>
    /// 有序分段先交给 concat 读取。独立轨道按实际输入显式映射，使用 copy 封装，避免重新编码。
    /// 输出仅写入暂存目录。封装进程退出后还要核对轨道与时长，随后由队列发布。
    /// 章节先写入 FFmpeg 元数据输入。verifying 在封装结束、FFprobe 开始前通知队列更新阶段。
    /// </summary>
    public async Task Mux(
        string[] inputs,
        bool segmented,
        string output,
        MediaOptions options,
        long seconds,
        CancellationToken ct,
        MediaExpectation expected,
        MediaMapping mapping,
        IReadOnlyList<MediaChapter>? chapters = null,
        Action? verifying = null
    )
    {
        if (!expected.Container.MatchesPath(output))
            throw new InvalidDataException("目标后缀与预期容器不符。");
        List<string> args = ["-v", "error", "-nostdin", "-y"];
        if (segmented && inputs.Length > 1)
        {
            // 清单只包含应用生成的片段文件名，按相对路径读取，不把用户标题写入 FFmpeg 脚本。
            var list = Path.Combine(Path.GetDirectoryName(inputs[0])!, "inputs.txt");
            await File.WriteAllLinesAsync(
                list,
                inputs.Select(f => "file '" + Path.GetFileName(f) + "'"),
                ct
            );
            args.AddRange(["-f", "concat", "-safe", "1", "-i", list]);
        }
        else
            foreach (var file in inputs)
                args.AddRange(["-i", file]);
        if (chapters is { Count: > 0 })
        {
            var metadata = Path.Combine(Path.GetDirectoryName(inputs[0])!, "chapters.ffmeta");
            var buffer = new StringBuilder().AppendLine(";FFMETADATA1");
            foreach (var chapter in chapters)
            {
                var title = chapter.Title.Replace("\\", "\\\\").Replace("=", "\\=").Replace(";", "\\;")
                    .Replace("#", "\\#").ReplaceLineEndings(" ");
                buffer.AppendLine("[CHAPTER]").AppendLine("TIMEBASE=1/1000")
                    .AppendLine($"START={chapter.StartMs}").AppendLine($"END={chapter.EndMs}")
                    .AppendLine("title=" + title);
            }
            await File.WriteAllTextAsync(metadata, buffer.ToString(), ct);
            args.AddRange(["-f", "ffmetadata", "-i", metadata, "-map_chapters",
                (segmented ? 1 : inputs.Length).ToString(CultureInfo.InvariantCulture)]);
        }
        void Map(MediaStream stream, string kind)
        {
            if (stream.Input < 0 || stream.Input >= (segmented ? 1 : inputs.Length) || stream.Track < 0)
                throw new ArgumentOutOfRangeException(nameof(mapping), "媒体输入或轨道编号无效。");
            args.AddRange(["-map", $"{stream.Input}:{kind}:{stream.Track}"]);
        }
        if (options.Mode != MediaMode.Audio)
            Map(mapping.Video, "v");
        if (options.Mode != MediaMode.Video)
            Map(mapping.Audio, "a");
        args.AddRange(["-c", "copy", output]);
        await Run("ffmpeg", args, ct);
        verifying?.Invoke();
        await Validate(output, output, options, seconds, expected, ct);
    }

    /// <summary>
    /// 比较待发布媒体的实际信息与目标规格。input 是已下载输入或暂存成品，
    /// target 提供用户确认的扩展名，expected 提供策略声明的容器与轨道要求。校验失败抛出 InvalidDataException，
    /// 让调用方保留原始输入供重新封装或继续排障。
    /// </summary>
    public async Task Validate(string input, string target, MediaOptions options, long seconds,
        MediaExpectation expected, CancellationToken ct)
    {
        var json = await Run(
            "ffprobe",
            [
                "-v",
                "error",
                "-show_entries",
                "stream=codec_type,codec_name,codec_tag_string,width,height,avg_frame_rate:format=format_name,duration,size:format_tags=major_brand:chapter=id",
                "-of",
                "json",
                input,
            ],
            ct
        );
        var probe = JsonNode.Parse(json) ?? throw new InvalidDataException("无法读取成品媒体信息。");
        var format = probe["format"];
        var streams = (probe["streams"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var video = streams.Where(n => Field(n, "codec_type") == "video").ToArray();
        var audio = streams.Where(n => Field(n, "codec_type") == "audio").ToArray();
        var wantedVideo = options.Mode == MediaMode.Audio ? 0 : 1;
        var wantedAudio = options.Mode == MediaMode.Video ? 0 : 1;
        var container = expected.Container.MatchesPath(target)
            && expected.Container.MatchesFormat(Field(format, "format_name"), Field(format?["tags"], "major_brand"));
        var length = new FileInfo(input).Length;
        var chapters = (probe["chapters"] as JsonArray)?.Count ?? 0;
        // MP4 章节还可能带一个 QuickTime 文本数据轨。视频和音频的数量仍须精确匹配。
        var chapterTracks = expected.Container.ProbeFormat == "mp4" && chapters > 0
            ? streams.Count(s => Field(s, "codec_type") == "data" && Field(s, "codec_tag_string") == "text")
            : 0;
        if (
            length <= 0 || !long.TryParse(Field(format, "size"), out var size) || length != size
            || !container || chapterTracks > 1 || streams.Length != wantedAudio + wantedVideo + chapterTracks
            || video.Length != wantedVideo || audio.Length != wantedAudio
        )
            throw new InvalidDataException("成品大小、容器或轨道数量与预期不符，已保留源文件。");
        var videoCodec = video.Length == 0 ? "" : Field(video[0], "codec_name");
        var audioCodec = audio.Length == 0 ? "" : Field(audio[0], "codec_name");
        var requiredAudio = expected.AudioCodec;
        if (expected.VideoCodec.Length > 0 && expected.VideoCodec != videoCodec
            || requiredAudio.Length > 0 && requiredAudio != audioCodec)
            throw new InvalidDataException("成品编码与所选规格不符，已保留源文件。");
        if (video.Length > 0)
        {
            if (!int.TryParse(Field(video[0], "width"), out var width) || width <= 0
                || !int.TryParse(Field(video[0], "height"), out var height) || height <= 0
                || expected.Width > 0 && width != expected.Width || expected.Height > 0 && height != expected.Height
                || expected.MaxShortEdge > 0 && Math.Min(width, height) > expected.MaxShortEdge)
                throw new InvalidDataException("成品分辨率与所选规格不符，已保留源文件。");
            var rate = Field(video[0], "avg_frame_rate").Split('/', 2);
            if (expected.FrameRate > 0 && (rate.Length != 2
                || !decimal.TryParse(rate[0], NumberStyles.Number, CultureInfo.InvariantCulture, out var frames)
                || !decimal.TryParse(rate[1], NumberStyles.Number, CultureInfo.InvariantCulture, out var unit)
                || unit <= 0 || Math.Abs(frames / unit - expected.FrameRate) > 0.15m))
                throw new InvalidDataException("成品帧率与所选规格不符，已保留源文件。");
        }
        if (seconds > 0 && (!double.TryParse(Field(format, "duration"), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var duration)
            || !double.IsFinite(duration) || Math.Abs(duration - seconds) > Math.Max(2, seconds * .02)))
            throw new InvalidDataException("成品时长与预期不符，已保留源文件。");
        if (expected.Chapters > 0 && chapters != expected.Chapters)
            throw new InvalidDataException("成品缺少所选章节，已保留源文件。");
    }

    private static string Field(JsonNode? node, string field) => node?[field]?.ToString() ?? "";
}
