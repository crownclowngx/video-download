using System.Globalization;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Optimization;

namespace VideoDownload.Infrastructure.Video2X;

public sealed class ClipProcessor(IVideoEngine host, MediaTools media) : IClipProcessor
{
    private readonly SemaphoreSlim gpu = new(1, 1);
    public string DirectoryPath => host.DirectoryPath;
    public Task<Engine> Inspect(string? directory, CancellationToken ct) => host.Inspect(directory, ct);
    public Task<string> Fingerprint(Recipe recipe, CancellationToken ct) => host.Fingerprint(recipe, ct);
    public Task SelectDirectory(string? directory, CancellationToken ct) => host.Select(directory ?? EngineHost.Default, ct);

    private static readonly HashSet<string> Types = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mkv", ".mov", ".m4v", ".webm", ".flv", ".avi", ".ts", ".wmv", ".mpg", ".mpeg" };

    public async Task<Scan> Scan(string[] paths, IProgress<string> progress, CancellationToken ct)
    {
        var tools = await media.Ensure(new Progress<Transfer>(), ct);
        return await Task.Run(async () =>
        {
            bool directory = paths.Length == 1 && Directory.Exists(paths[0]);
            string root = directory ? Path.TrimEndingDirectorySeparator(paths[0]) : Path.GetDirectoryName(paths[0])!;
            var result = new Scan(root, [], []);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>(paths);
            while (pending.TryPop(out var path))
            {
                ct.ThrowIfCancellationRequested();
                if (!seen.Add(path)) continue;
                try
                {
                    if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    {
                        result.Issues.Add("跳过链接 · " + path);
                        continue;
                    }
                    if (Directory.Exists(path))
                    {
                        if (path != root && path.EndsWith("-优化", StringComparison.Ordinal))
                        {
                            result.Issues.Add("跳过优化目录 · " + path);
                            continue;
                        }
                        foreach (var child in Directory.EnumerateFileSystemEntries(path)) pending.Push(child);
                        continue;
                    }
                    if (!Types.Contains(Path.GetExtension(path)) || path.EndsWith(".part.mp4", StringComparison.OrdinalIgnoreCase))
                        continue;
                    progress.Report($"已发现 {result.Files.Count} 个视频 · {Path.GetFileName(path)}");
                    var input = await Probe(tools, path, directory ? Path.GetRelativePath(root, path) : Path.GetFileName(path), ct);
                    input.Check();
                    result.Files.Add(input);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    result.Issues.Add("无法读取 · " + path);
                }
            }
            result.Files.Sort((a,b) => StringComparer.OrdinalIgnoreCase.Compare(a.Relative, b.Relative));
            return result;
        }, ct);
    }

    private static string Num(double n) => n.ToString("0.######", CultureInfo.InvariantCulture);
    private static double Value(JsonNode? n) => double.TryParse(n?.ToString(), CultureInfo.InvariantCulture,
        out var d) && double.IsFinite(d) ? d : 0;

    private static async Task<Clip> Probe(MediaSession tools, string path, string relative, CancellationToken ct)
    {
        var file = new FileInfo(path);
        var modified = file.LastWriteTimeUtc.Ticks;
        var json = await tools.Run("ffprobe", ["-v","error","-protocol_whitelist","file","-of","json",
            "-show_entries","stream=codec_type,codec_name,width,height,avg_frame_rate,duration:stream_disposition=attached_pic:stream_side_data=rotation:format=duration:chapter=id",path], ct);
        var data = JsonNode.Parse(json)!;
        var streams = data["streams"]!.AsArray().OfType<JsonObject>().ToList();
        var video = streams.Single(s => s["codec_type"]?.ToString() == "video" && Value(s["disposition"]?["attached_pic"]) == 0);
        var rate = video["avg_frame_rate"]?.ToString().Split('/');
        double fps = rate?.Length == 2 && double.TryParse(rate[1], out var den) && den > 0 &&
            double.TryParse(rate[0], out var num) ? num / den : 0;
        var seconds = Value(video["duration"]);
        if (seconds <= 0) seconds = Value(data["format"]?["duration"]);
        int width = (int)Value(video["width"]), height = (int)Value(video["height"]);
        if (seconds <= 0 || width <= 0 || height <= 0 || video["side_data_list"]?.AsArray().Any(s => Value(s?["rotation"]) != 0) == true)
            throw new InvalidDataException("无法确认视频时长或旋转方向。");
        var audio = streams.Where(s => s["codec_type"]?.ToString() == "audio").ToArray();
        bool convertAudio = audio.Any(a => a["codec_name"]?.ToString() is not ("aac" or "mp3" or "alac" or "ac3" or "eac3"));
        bool subtitles = streams.Any(s => s["codec_type"]?.ToString() == "subtitle");
        return new(path, relative, file.Length, modified, width, height, seconds, fps, audio.Length, convertAudio, subtitles);
    }

    public async Task Process(Clip clip, Recipe recipe, string staging, IProgress<Reading> progress, CancellationToken ct)
    {
        await gpu.WaitAsync(ct);
        var video = staging + ".video.part.mp4";
        try
        {
            clip.Check();
            var engine = await Inspect(null, ct);
            var tools = await media.Ensure(new Progress<Transfer>(), ct);
            await host.Encode(engine, recipe, clip.Source, video, progress, ct);
            progress.Report(new("封装与校验", .999));
            List<string> args = ["-nostdin","-v","error","-n","-i",video,"-protocol_whitelist","file","-i",clip.Source,
                "-map","0:v:0","-map","1:a?","-map_chapters","1","-c:v","copy","-c:a",
                clip.ConvertAudio ? "aac" : "copy","-movflags","+faststart",staging];
            await tools.Run("ffmpeg", args, ct);
            var result = await Probe(tools, staging, "", ct);
            if (result.Width != clip.Width * recipe.Scale || result.Height != clip.Height * recipe.Scale ||
                result.AudioTracks != clip.AudioTracks || Math.Abs(result.Seconds - clip.Seconds) > Math.Max(.25, 3 / Math.Max(1,clip.Fps)))
                throw new InvalidDataException("成品分辨率、时长或音轨校验未通过。");
        }
        finally
        {
            gpu.Release();
            try { File.Delete(video); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public async Task<byte[]> Still(Clip clip, double start, CancellationToken ct)
    {
        var tools = await media.Ensure(new Progress<Transfer>(), ct);
        var path = Path.Combine(Path.GetTempPath(), $"shiliu-preview-{Guid.NewGuid():N}.jpg");
        try
        {
            await tools.Run("ffmpeg", ["-nostdin", "-v", "error", "-ss", Num(start), "-protocol_whitelist", "file",
                "-i", clip.Source, "-map", "0:V:0", "-frames:v", "1", "-vf", "scale=720:-2", "-q:v", "2", path], ct);
            return await File.ReadAllBytesAsync(path, ct);
        }
        finally { File.Delete(path); }
    }

    // 两侧由同一个 FFmpeg 滤镜按时间戳合成一帧，播放和缩放共享时间轴，无需再引入播放器。
    public async Task<Comparison> Compare(Clip clip, Recipe recipe, double start, IProgress<Reading> progress, CancellationToken ct)
    {
        progress.Report(new("等待显卡空闲"));
        await gpu.WaitAsync(ct);
        string? temp = null;
        try
        {
            clip.Check();
            var engine = await Inspect(null, ct);
            var tools = await media.Ensure(new Progress<Transfer>(), ct);
            temp = Directory.CreateTempSubdirectory("shiliu-preview-").FullName;
            string source = Path.Combine(temp, "source.mkv"), result = Path.Combine(temp, "result.mp4");
            progress.Report(new("截取原片"));
            await tools.Run("ffmpeg", ["-nostdin","-v","error","-ss", Num(Math.Clamp(start,0,Math.Max(0,clip.Seconds-10))),
                "-protocol_whitelist","file","-i",clip.Source,"-t","10","-map","0:V:0","-c:v","ffv1","-an",source],ct);
            double speed = await host.Encode(engine, recipe, source, result, progress, ct);
            progress.Report(new("正在生成同步对比"));
            const string scale = "setpts=PTS-STARTPTS,fps=10,scale=960:540:force_original_aspect_ratio=decrease,pad=960:540:(ow-iw)/2:(oh-ih)/2,setsar=1";
            await tools.Run("ffmpeg", ["-nostdin","-v","error","-i",source,"-i",result,"-filter_complex",
                $"[0:v]{scale}[a];[1:v]{scale}[b];[a][b]hstack=shortest=1","-frames:v","100","-q:v","2",Path.Combine(temp,"%03d.jpg")],ct);
            int count = Directory.GetFiles(temp, "*.jpg").Length;
            if (count < 1) throw new InvalidDataException("没有可供对照的画面。");
            clip.Check();
            return new(temp, count, speed);
        }
        catch
        {
            if (temp != null) new Comparison(temp, 0, 0).Dispose();
            throw;
        }
        finally { gpu.Release(); }
    }
}
