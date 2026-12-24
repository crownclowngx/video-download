using System.Globalization;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Optimization;

namespace VideoDownload.Infrastructure.Video2X;

public sealed class ClipProcessor(IVideoEngine host, MediaTools media, ClipScratch scratch) : IClipProcessor
{
    private readonly SemaphoreSlim gpu = new(1, 1);
    public string DirectoryPath => host.DirectoryPath;
    public string DefaultDirectory => host.DefaultDirectory;
    public bool Installed => host.Installed;
    public async Task<Engine> Inspect(string? directory, CancellationToken ct)
    {
        var engine = await host.Inspect(directory, ct);
        await CheckMedia(ct);
        return engine;
    }

    private async Task CheckMedia(CancellationToken ct)
    {
        if (!MediaTools.HasPair(media.CurrentDirectory))
            throw new EnvironmentFailure("缺少 FFmpeg 或 FFprobe，请检查外部工具目录。");
        await media.Ensure(new Progress<Transfer>(), ct);
    }

    public async Task<Binding> Prepare(Recipe recipe, CancellationToken ct)
    {
        try
        {
            await media.Ensure(new Progress<Transfer>(), ct);
            return await host.Prepare(recipe, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { throw new EnvironmentFailure(LocalData.Reason(ex)); }
    }

    private async Task<Binding> Verify(Recipe recipe, string key, CancellationToken ct)
    {
        var binding = await Prepare(recipe, ct);
        if (binding.Key != key)
            throw new EnvironmentFailure("工具、显卡、驱动或模型已变化，请恢复原配置或重新创建任务。");
        return binding;
    }
    public async Task<Engine> SelectDirectory(string? directory, CancellationToken ct)
    {
        await CheckMedia(ct);
        return await host.Select(directory ?? DefaultDirectory, ct);
    }

    public async Task<Engine> Import(string archive, CancellationToken ct)
    {
        await CheckMedia(ct);
        return await host.Import(archive, ct);
    }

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
                    LocalOutputs.CheckPath(path);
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
                    if (!Types.Contains(Path.GetExtension(path)))
                        continue;
                    progress.Report($"已发现 {result.Files.Count} 个视频 · {Path.GetFileName(path)}");
                    var input = await Probe(tools, path, directory ? Path.GetRelativePath(root, path) : Path.GetFileName(path), ct);
                    input.Check();
                    result.Files.Add(input);
                }
                catch (IOException ex) { result.Issues.Add(ex.Message); }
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

    private async Task Encode(MediaSession tools, Binding engine, Recipe recipe, string input, string output,
        IProgress<Reading> progress, CancellationToken ct)
    {
        var result = await host.Encode(engine, recipe, input, output, progress, ct);
        if (result.FramesToVerify is not long frames) return;

        progress.Report(new("Video2X 退出异常，正在逐帧校验", .999));
        async Task<long> CountFrames(string path)
        {
            var report = await tools.Run("ffmpeg", ["-nostdin","-v","error","-xerror","-stats_period","3600",
                "-progress","pipe:1","-protocol_whitelist","file","-i",path,"-map","0:V:0",
                "-fps_mode","passthrough","-f","null","-"], ct);
            var lines = report.Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries);
            var count = lines.LastOrDefault(s => s.StartsWith("frame=", StringComparison.Ordinal));
            if (lines.LastOrDefault() != "progress=end" || count == null ||
                !long.TryParse(count.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                throw new InvalidDataException();
            return n;
        }
        try
        {
            if (frames > 0 && await CountFrames(output) == frames)
            {
                var difference = await CountFrames(input) - frames;
                if (difference == 0) return;
                // 6.4.0 直读 H.264 时末尾可能少解码器重排缓冲中的帧。FFV1 试片没有此延迟。
                if (difference is > 0 and <= 3)
                {
                    var stream = await tools.Run("ffprobe", ["-v","error","-protocol_whitelist","file",
                        "-select_streams","V:0","-show_entries","stream=codec_name,has_b_frames","-of","json",input], ct);
                    var video = JsonNode.Parse(stream)?["streams"]?[0];
                    if (video?["codec_name"]?.ToString() == "h264" && Value(video["has_b_frames"]) == difference)
                        return;
                }
            }
        }
        catch (InvalidDataException) { /* 解码出错时按工具故障暂停后续任务。 */ }
        throw new EnvironmentFailure("Video2X 异常退出后未通过逐帧校验，请更新显卡驱动并重新试片。");
    }

    public async Task Process(Clip clip, Recipe recipe, string engineKey, string staging, IProgress<Reading> progress, CancellationToken ct)
    {
        await gpu.WaitAsync(ct);
        var video = staging + ".video.part.mp4";
        try
        {
            LocalOutputs.CheckPath(clip.Source);
            clip.Check();
            var engine = await Verify(recipe, engineKey, ct);
            var tools = await media.Ensure(new Progress<Transfer>(), ct);
            LocalOutputs.CheckPath(clip.Source);
            LocalOutputs.CheckPath(Path.GetDirectoryName(staging)!);
            clip.Check();
            await Guard(staging, async token =>
            {
                await Encode(tools, engine, recipe, clip.Source, video, progress, token);
                Space(staging, new FileInfo(video).Length + Capacity.Margin);
            }, ct);
            progress.Report(new("封装与校验", .999));
            List<string> args = ["-nostdin","-v","error","-n","-i",video,"-protocol_whitelist","file","-i",clip.Source,
                "-map","0:v:0","-map","1:a?","-map_chapters","1","-c:v","copy","-c:a",
                clip.ConvertAudio ? "aac" : "copy","-movflags","+faststart",staging];
            await Guard(staging, token => tools.Run("ffmpeg", args, token), ct);
            var result = await Probe(tools, staging, "", ct);
            if (result.Width != clip.Width * recipe.Scale || result.Height != clip.Height * recipe.Scale ||
                result.AudioTracks != clip.AudioTracks || Math.Abs(result.Seconds - clip.Seconds) > Math.Max(.25, 3 / Math.Max(1,clip.Fps)))
                throw new InvalidDataException("成品分辨率、时长或音轨校验未通过。");
        }
        finally { gpu.Release(); }
    }

    public async Task<byte[]> Still(Clip clip, double start, CancellationToken ct)
    {
        LocalOutputs.CheckPath(clip.Source);
        clip.Check();
        var tools = await media.Ensure(new Progress<Transfer>(), ct);
        using var temp = scratch.Begin();
        var path = Path.Combine(temp.Path, "still.jpg");
        await tools.Run("ffmpeg", ["-nostdin", "-v", "error", "-ss", Num(start), "-protocol_whitelist", "file",
            "-i", clip.Source, "-map", "0:V:0", "-frames:v", "1", "-vf", "scale=720:-2", "-q:v", "2", path], ct);
        return await File.ReadAllBytesAsync(path, ct);
    }

    // 两侧由同一个 FFmpeg 滤镜按时间戳合成一帧，播放和缩放共享时间轴，无需再引入播放器。
    public async Task<Comparison> Compare(Clip clip, Recipe recipe, string engineKey, double start, IProgress<Reading> progress, CancellationToken ct)
    {
        progress.Report(new("等待显卡空闲"));
        await gpu.WaitAsync(ct);
        Scratch? temp = null;
        try
        {
            clip.Check();
            var engine = await Verify(recipe, engineKey, ct);
            var tools = await media.Ensure(new Progress<Transfer>(), ct);
            LocalOutputs.CheckPath(clip.Source);
            temp = scratch.Begin();
            double duration = Math.Min(10, clip.Seconds);
            var frames = duration * (clip.Fps > 0 ? clip.Fps : 30);
            Space(temp.Path, checked((long)(frames * clip.Width * clip.Height * 3) + Capacity.Margin));
            string source = Path.Combine(temp.Path, "source.mkv"), result = Path.Combine(temp.Path, "result.mp4");
            progress.Report(new("截取原片"));
            await Guard(source, token => tools.Run("ffmpeg", ["-nostdin","-v","error","-ss", Num(Math.Clamp(start,0,Math.Max(0,clip.Seconds-10))),
                "-protocol_whitelist","file","-i",clip.Source,"-t","10","-map","0:V:0","-c:v","ffv1","-an",source],token),ct);
            var timer = Stopwatch.StartNew();
            await Guard(result, token => Encode(tools, engine, recipe, source, result, progress, token), ct);
            var speed = clip.Fps > 0 ? duration * clip.Fps / timer.Elapsed.TotalSeconds : 0;
            var output = await Probe(tools, result, "", ct);
            if (output.Width != clip.Width * recipe.Scale || output.Height != clip.Height * recipe.Scale ||
                Math.Abs(output.Seconds - duration) > Math.Max(.25, 3 / Math.Max(1, clip.Fps)))
                throw new EnvironmentFailure("试片输出尺寸或时长异常，请核对显卡和编码设置。");
            progress.Report(new("正在生成同步对比"));
            const string scale = "setpts=PTS-STARTPTS,fps=10,scale=960:540:force_original_aspect_ratio=decrease,pad=960:540:(ow-iw)/2:(oh-ih)/2,setsar=1";
            await Guard(result, token => tools.Run("ffmpeg", ["-nostdin","-v","error","-i",source,"-i",result,"-filter_complex",
                $"[0:v]{scale}[a];[1:v]{scale}[b];[a][b]hstack=shortest=1","-frames:v","100","-q:v","2",Path.Combine(temp.Path,"%03d.jpg")],token),ct);
            int count = Directory.GetFiles(temp.Path, "*.jpg").Length;
            if (count < 1) throw new InvalidDataException("没有可供对照的画面。");
            clip.Check();
            return new(temp, count, new(clip, recipe, engineKey, output.Seconds, output.Bytes, speed));
        }
        catch
        {
            temp?.Dispose();
            throw;
        }
        finally { gpu.Release(); }
    }

    private static void Space(string path, long required)
    {
        var root = Path.GetPathRoot(path)!;
        Capacity.Check(new DriveInfo(root).AvailableFreeSpace, required, root);
    }

    private static async Task Guard(string path, Func<CancellationToken, Task> work, CancellationToken ct)
    {
        Space(path, Capacity.Margin);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var task = work(source.Token);
        try
        {
            while (await Task.WhenAny(task, Task.Delay(1500, source.Token)) != task)
            {
                ct.ThrowIfCancellationRequested();
                Space(path, Capacity.Margin);
            }
            await task;
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("no space left", StringComparison.OrdinalIgnoreCase))
        {
            throw new EnvironmentFailure("磁盘空间不足，请释放空间后重试。");
        }
        catch (Exception) when (!task.IsCompleted || ct.IsCancellationRequested)
        {
            source.Cancel();
            try { await task; } catch (Exception) { }
            throw;
        }
    }

    public async Task<byte[]> Detail(Comparison preview, int frame, double x, double y, CancellationToken ct)
    {
        var sample = preview.Sample;
        var scale = sample.Settings.Scale;
        var clip = sample.Source;
        // 鼠标坐标来自带黑边的全景。换算回实际画面，在缩小之前截取同一片像素。
        double ratio = Math.Min(1d / clip.Width, 9d / (16 * clip.Height));
        int w = Math.Min(clip.Width, 480 / scale) & ~1;
        int h = Math.Min(clip.Height, 270 / scale) & ~1;
        int left = Math.Clamp((int)((x - .5) / ratio + (clip.Width - w) / 2d), 0, clip.Width - w) & ~1;
        int top = Math.Clamp((int)((y - .5) * 9 / 16 / ratio + (clip.Height - h) / 2d), 0, clip.Height - h) & ~1;
        string Crop(int n) => $"crop={w*n}:{h*n}:{left*n}:{top*n},setpts=PTS-STARTPTS,fps=10,select=eq(n\\,{frame})," +
            $"scale={w*scale}:{h*scale}:flags=lanczos,pad=480:270:(ow-iw)/2:(oh-ih)/2,setsar=1";
        var tools = await media.Ensure(new Progress<Transfer>(), ct);
        string FileIn(string name) => Path.Combine(preview.Folder, name);
        var image = FileIn($"{Guid.NewGuid():N}.png");
        try
        {
            await tools.Run("ffmpeg", ["-nostdin", "-v", "error", "-i", FileIn("source.mkv"), "-i", FileIn("result.mp4"),
                "-filter_complex", $"[0:v]{Crop(1)}[a];[1:v]{Crop(scale)}[b];[a][b]hstack=shortest=1",
                "-frames:v", "1", image], ct);
            return await File.ReadAllBytesAsync(image, ct);
        }
        finally { File.Delete(image); }
    }
}
