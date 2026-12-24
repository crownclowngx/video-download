using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using VideoDownload.Optimization;

namespace VideoDownload.Infrastructure.Video2X;

public sealed class OptimizationStore(LocalData local) : IOptimizationStore
{
    private string path => local.Location("optimization.json");
    public List<Batch> Read()
    {
        try
        {
            var jobs = JsonSerializer.Deserialize<List<Batch>>(File.ReadAllBytes(path),
                new JsonSerializerOptions { RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true });
            if (jobs == null || jobs.Any(b => b == null || b.Files.Count == 0 || !b.Settings.Valid ||
                b.Files.Any(f => f == null || !Path.IsPathFullyQualified(f.Target) ||
                    !Path.IsPathFullyQualified(f.Input.Source) || f.Input.Seconds <= 0 || !Enum.IsDefined(f.State) ||
                    f.Input.Width <= 0 || f.Input.Height <= 0 || f.Input.Seconds > 31536000 || f.Input.Fps < 0))) throw new JsonException();
            return jobs;
        }
        catch (FileNotFoundException) { return []; }
        catch (JsonException)
        {
            File.Move(path, path + "." + DateTime.UtcNow.Ticks + ".bak");
            return [];
        }
    }

    public void Save(List<Batch> batches) => LocalData.Atomic(path, JsonSerializer.SerializeToUtf8Bytes(batches));
}

// 非空时进程在写完文件后异常退出，调用方必须独立验证输入和输出。
public readonly record struct EncodeResult(long? FramesToVerify);

public interface IVideoEngine
{
    string DirectoryPath { get; }
    string DefaultDirectory { get; }
    bool Installed { get; }
    Task<Engine> Inspect(string? directory, CancellationToken ct);
    Task<Engine> Select(string path, CancellationToken ct);
    Task<Engine> Import(string archive, CancellationToken ct);
    Task<Binding> Prepare(Recipe r, CancellationToken ct);
    Task<EncodeResult> Encode(Binding binding, Recipe recipe, string input, string output,
        IProgress<Reading> progress, CancellationToken ct);
}

/// <summary>仅在本地运行命令行版。设备编号来自当前机器的 Vulkan 枚举，优先使用独显。</summary>
public sealed class EngineHost(LocalData data, string? defaultDirectory = null) : IVideoEngine
{
    private static readonly Regex Frame = new(@"frame=\s*(\d+)/(\d+).*?fps=\s*([\d.]+)", RegexOptions.CultureInvariant);
    private static readonly Regex Device = new(@"(?m)^(\d+)\.\s+([^\r\n]+)\r?\n\s*Type:\s*([^\r\n]+)");
    private string config => data.Location("video2x-directory.txt");
    public string DirectoryPath => File.Exists(config) ? File.ReadAllText(config) : DefaultDirectory;
    public string DefaultDirectory { get; } = defaultDirectory ?? Path.Combine(AppContext.BaseDirectory, "tools", "video2x");
    public bool Installed
    {
        get
        {
            try { return File.Exists(Path.Combine(DirectoryPath, "video2x.exe")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    public async Task<Engine> Inspect(string? directory, CancellationToken ct)
    {
        var engine = await Detect(directory, ct);
        foreach (var mode in Enum.GetValues<Preset>())
        foreach (var scale in new[] {2, 3, 4})
        {
            if (mode == Preset.Camera && scale != 4) continue;
            var stem = Stem(new Recipe(mode, scale));
            Require(engine.Directory, "models/" + stem + ".bin");
            Require(engine.Directory, "models/" + stem + ".param");
        }
        return engine;
    }

    private static string Require(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
            throw new EnvironmentFailure("工具不完整，缺少或损坏 " + name);
        return path;
    }

    private async Task<Engine> Detect(string? directory, CancellationToken ct)
    {
        var path = Path.GetFullPath(directory ?? DirectoryPath);
        if (!File.Exists(Path.Combine(path, "video2x.exe")))
            throw new EnvironmentFailure("缺少 video2x.exe，请在设置 → 外部工具中选择完整目录。");
        if (OperatingSystem.IsWindows())
        {
            foreach (var dll in new[] { "msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll" })
                if (!File.Exists(Path.Combine(Environment.SystemDirectory, dll)) && !File.Exists(Path.Combine(path, dll)))
                    throw new EnvironmentFailure("缺少 " + dll + "，请安装 Microsoft Visual C++ v14 x64 运行库。");
            if (!File.Exists(Path.Combine(Environment.SystemDirectory, "vulkan-1.dll")))
                throw new EnvironmentFailure("缺少 Vulkan 运行环境，请安装显卡厂商提供的完整驱动。");
        }
        foreach (var name in new[] { "libvideo2x.dll", "avcodec-61.dll", "ncnn.dll",
            "librealcugan-ncnn-vulkan.dll", "librealesrgan-ncnn-vulkan.dll" })
            Require(path, name);
        var version = (await Invoke(path, ["-V"], null, ct)).Text.Trim();
        if (!version.Equals("Video2X version 6.4.0", StringComparison.Ordinal))
            throw new InvalidDataException("请使用 Video2X 6.4.0 命令行版。");
        var list = (await Invoke(path, ["-l"], null, ct)).Text;
        var devices = ParseDevices(list);
        if (devices.Length == 0) throw new InvalidOperationException("没有找到 Vulkan 设备，请检查显卡和驱动。");
        return new(path, "6.4.0", devices);
    }

    public async Task<Engine> Select(string path, CancellationToken ct)
    {
        var engine = await Inspect(path, ct);
        ct.ThrowIfCancellationRequested();
        SaveDirectory(engine.Directory);
        return engine;
    }

    public async Task<Engine> Import(string archive, CancellationToken ct)
    {
        var engine = await VideoPackage.Install(archive, DefaultDirectory, Inspect, ct);
        SaveDirectory(engine.Directory);
        return engine;
    }

    private void SaveDirectory(string path)
    {
        if (string.Equals(path, DefaultDirectory, StringComparison.OrdinalIgnoreCase))
            File.Delete(config); // 便携目录随应用移动。
        else LocalData.Atomic(config, Encoding.UTF8.GetBytes(path));
    }

    public static Adapter[] ParseDevices(string list)
    {
        var matches = Device.Matches(list);
        return matches.Select((m, i) => new Adapter(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
            m.Groups[2].Value.Trim(), m.Groups[3].Value.StartsWith("Discrete", StringComparison.OrdinalIgnoreCase),
            list[m.Index..(i + 1 == matches.Count ? list.Length : matches[i + 1].Index)].Trim())).ToArray();
    }

    public static string Encoder(Adapter device, Recipe recipe)
    {
        if (!recipe.Hardware) return recipe.Hevc ? "libx265" : "libx264";
        var name = device.Name.ToUpperInvariant();
        var vendor = name.Contains("NVIDIA") ? "nvenc" :
            name.Contains("AMD") || name.Contains("RADEON") ? "amf" :
            name.Contains("INTEL") ? "qsv" : throw new EnvironmentFailure("此设备无法确定硬件编码器，请选择软件编码。");
        return (recipe.Hevc ? "hevc_" : "h264_") + vendor;
    }

    private static string Model(Recipe r) => r.Mode switch
    {
        Preset.Course => "realesr-animevideov3",
        Preset.Board => "models-se",
        Preset.Camera when r.Scale == 4 => "realesrgan-plus",
        _ => throw new InvalidDataException("当前模型不支持该倍率。")
    };

    private static string Stem(Recipe r) => r.Mode == Preset.Board
        ? $"realcugan/models-se/up{r.Scale}x-no-denoise"
        : $"realesrgan/{Model(r)}-x{r.Scale}";

    public async Task<Binding> Prepare(Recipe r, CancellationToken ct)
    {
        var e = await Detect(null, ct);
        var stem = Stem(r);
        var device = e.Pick(r);
        var encoder = Encoder(device, r);
        var hashes = new List<string> { e.Version, e.Directory, device.Identity, encoder, stem, r.Quality.ToString(CultureInfo.InvariantCulture) };
        foreach (var name in new[] { "video2x.exe", "libvideo2x.dll", "avcodec-61.dll", "ncnn.dll",
            r.Mode == Preset.Board ? "librealcugan-ncnn-vulkan.dll" : "librealesrgan-ncnn-vulkan.dll", "models/" + stem + ".bin", "models/" + stem + ".param" })
        {
            var path = Require(e.Directory, name);
            await using var fs = File.OpenRead(path);
            hashes.Add(Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)));
        }
        return new(e, device, encoder, string.Join('|', hashes));
    }

    public static List<string> Arguments(Binding binding, Recipe recipe, string input, string output)
    {
        var device = binding.Device.Id.ToString(CultureInfo.InvariantCulture);
        var board = recipe.Mode == Preset.Board;
        var args = new List<string> { "-i", input, "-o", output, "-d", device,
            "-p", board ? "realcugan" : "realesrgan", board ? "--realcugan-model" : "--realesrgan-model",
            Model(recipe), "-s", recipe.Scale.ToString(), "--no-copy-streams", "--pix-fmt", recipe.Hardware ? "nv12" : "yuv420p",
            "-c", binding.Encoder };
        var q = recipe.Quality switch { 1 => "16", 2 => "24", _ => "19" };
        string[] options = binding.Encoder switch
        {
            "h264_nvenc" or "hevc_nvenc" => ["rc=constqp", "qp=" + q],
            "h264_amf" or "hevc_amf" => ["rc=cqp", "qp_i=" + q, "qp_p=" + q],
            "h264_qsv" or "hevc_qsv" => ["global_quality=" + q],
            _ => ["preset=fast", "crf=" + q]
        };
        foreach (var option in options) args.AddRange(["-e", option]);
        if (board) args.AddRange(["-n", "0"]);
        return args;
    }

    public async Task<EncodeResult> Encode(Binding binding, Recipe recipe, string input, string output,
        IProgress<Reading> progress, CancellationToken ct)
    {
        var args = Arguments(binding, recipe, input, output);
        var clock = Stopwatch.StartNew();
        double last = 0;
        var run = await Invoke(binding.Engine.Directory, args, line =>
        {
            var m = Frame.Match(line);
            if (!m.Success || !double.TryParse(m.Groups[1].Value, out var n) ||
                !double.TryParse(m.Groups[2].Value, out var total)) return;
            if (clock.Elapsed.TotalMilliseconds - last < 240) return;
            last = clock.Elapsed.TotalMilliseconds;
            double.TryParse(m.Groups[3].Value, CultureInfo.InvariantCulture, out var speed);
            progress.Report(new("优化中", total > 0 ? Math.Clamp(n / total, 0, .999) : 0, speed));
        }, ct, (binding.Device, input, output, recipe.Hardware));
        return run.Encoding;
    }

    // Intel Vulkan 驱动可能在 Video2X 6.4.0 写出完整摘要后崩溃。退出码本身不能证明成功。
    public static long? CompletedFrames(int exitCode, Adapter device, string stdout, string input, string output)
    {
        if (exitCode != unchecked((int)0xc0000409) ||
            !device.Name.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return null;
        var lines = stdout.Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries);
        const string prefix = "Total frames processed: ";
        if (lines.Length < 7 || !lines[^7].EndsWith("[info] Video processed successfully", StringComparison.Ordinal)
            || lines[^6] != "====== Video2X Processing summary ======"
            || lines[^5] != "Video file processed: " + input
            || !lines[^4].StartsWith(prefix, StringComparison.Ordinal)
            || !lines[^3].StartsWith("Total time taken: ", StringComparison.Ordinal)
            || !lines[^2].StartsWith("Average processing speed: ", StringComparison.Ordinal)
            || lines[^1] != "Output written to: " + output) return null;
        return long.TryParse(lines[^4].AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture,
            out var frames) && frames > 0 ? frames : null;
    }

    private static async Task<(string Text, EncodeResult Encoding)> Invoke(string path, List<string> args,
        Action<string>? line, CancellationToken ct, (Adapter Device, string Input, string Output, bool Hardware)? job = null)
    {
        var exe = Path.Combine(path, "video2x.exe");
        if (!File.Exists(exe)) throw new EnvironmentFailure("找不到 video2x.exe，请在设置 → 外部工具中选择目录。");
        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = path, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        ct.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start()) throw new EnvironmentFailure("无法启动 Video2X。");
        }
        catch (System.ComponentModel.Win32Exception)
        { throw new EnvironmentFailure("无法启动 Video2X，请检查 x64 运行库、执行权限和安装目录。"); }
        async Task<string> Drain(StreamReader stream, Action<string>? receive)
        {
            var text = new StringBuilder();
            while (await stream.ReadLineAsync().ConfigureAwait(false) is { } value)
            {
                receive?.Invoke(value);
                if (text.Length > 32768) text.Remove(0, 16384);
                text.AppendLine(value);
            }
            return text.ToString();
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (line == null) limit.CancelAfter(TimeSpan.FromSeconds(15));
        var stdout = Drain(process.StandardOutput, line);
        var stderr = Drain(process.StandardError, null);
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync();
            await Task.WhenAll(stdout, stderr);
            if (!ct.IsCancellationRequested) throw new EnvironmentFailure("设备检测超时，请检查 Vulkan 驱动和运行库。");
            throw;
        }
        var log = await stdout;
        var result = log + await stderr;
        ct.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
        {
            if (Regex.IsMatch(result, "no space left|disk full", RegexOptions.IgnoreCase))
                throw new EnvironmentFailure("磁盘空间不足，请释放空间后重试。");
            if (line != null && Regex.IsMatch(result, "invalid data found|error opening input|failed to open input|failed to decode|no video stream", RegexOptions.IgnoreCase))
                throw new InvalidDataException("无法解码，请检查输入视频。");
            if (process.ExitCode == unchecked((int)0xc0000135) || process.ExitCode == unchecked((int)0xc0000139))
                throw new EnvironmentFailure("运行库缺失或版本过低，请更新 Visual C++ v14 x64 运行库并核对完整工具目录。");
            if (job is {} encode &&
                CompletedFrames(process.ExitCode, encode.Device, log, encode.Input, encode.Output) is long frames)
                return (result, new(frames));
            if (process.ExitCode == unchecked((int)0xc0000409))
                throw new EnvironmentFailure("Video2X 异常退出 (0xC0000409)，请更新显卡驱动并重新试片。");
            throw new EnvironmentFailure($"Video2X 退出码 {process.ExitCode}，请检查 Vulkan 驱动、显存和模型。" +
                (job?.Hardware == true ? "硬件编码不可用时请切换为软件编码后重新试片。" : ""));
        }
        return (result, default);
    }
}
