using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using VideoDownload.Optimization;

namespace VideoDownload.Infrastructure.Video2X;

public sealed class OptimizationStore(LocalData local) : IOptimizationStore
{
    private readonly string path = local.Location("optimization.json");
    public List<Batch> Read()
    {
        if (!File.Exists(path)) return [];
        try
        {
            var jobs = JsonSerializer.Deserialize<List<Batch>>(File.ReadAllBytes(path),
                new JsonSerializerOptions { RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true });
            if (jobs == null || jobs.Any(b => b == null || b.Files.Count == 0 || !b.Settings.Valid ||
                b.Files.Any(f => f == null || !Path.IsPathFullyQualified(f.Target) ||
                    !Path.IsPathFullyQualified(f.Input.Source) || f.Input.Seconds <= 0))) throw new JsonException();
            return jobs;
        }
        catch (JsonException)
        {
            File.Move(path, path + "." + DateTime.UtcNow.Ticks + ".bak");
            return [];
        }
    }

    public void Save(List<Batch> batches) => LocalData.Atomic(path, JsonSerializer.SerializeToUtf8Bytes(batches));
}

public interface IVideoEngine
{
    string DirectoryPath { get; }
    Task<Engine> Inspect(string? directory, CancellationToken ct);
    Task Select(string path, CancellationToken ct);
    Task<string> Fingerprint(Recipe r, CancellationToken ct);
    Task<double> Encode(Engine engine, Recipe recipe, string input, string output,
        IProgress<Reading> progress, CancellationToken ct);
}

/// <summary>仅在本地运行命令行版。设备编号来自当前机器的 Vulkan 枚举，优先使用独显。</summary>
public sealed class EngineHost(LocalData data) : IVideoEngine
{
    private static readonly Regex Frame = new(@"frame=\s*(\d+)/(\d+).*?fps=\s*([\d.]+)", RegexOptions.CultureInvariant);
    private static readonly Regex Device = new(@"(?m)^(\d+)\.\s+([^\r\n]+)\r?\n\s*Type:\s*([^\r\n]+)");
    private readonly string config = data.Location("video2x-directory.txt");
    public string DirectoryPath => File.Exists(config) ? File.ReadAllText(config) : Default;
    public static string Default => Path.Combine(AppContext.BaseDirectory, "tools", "video2x");

    public async Task<Engine> Inspect(string? directory, CancellationToken ct)
    {
        var path = directory ?? DirectoryPath;
        var version = (await Invoke(path, ["-V"], null, ct)).Trim();
        if (!version.Equals("Video2X version 6.4.0", StringComparison.Ordinal))
            throw new InvalidDataException("请使用 Video2X 6.4.0 命令行版。");
        var list = await Invoke(path, ["-l"], null, ct);
        var devices = Device.Matches(list).Select(m =>
            $"{m.Groups[1].Value}. {m.Groups[2].Value.Trim()}" +
            (m.Groups[3].Value.StartsWith("Discrete", StringComparison.OrdinalIgnoreCase) ? " · 独显" : "")).ToArray();
        if (devices.Length == 0) throw new InvalidOperationException("没有找到 Vulkan 设备，请检查显卡和驱动。");
        return new(path, "6.4.0", devices);
    }

    public async Task Select(string path, CancellationToken ct)
    {
        await Inspect(path, ct);
        LocalData.Atomic(config, Encoding.UTF8.GetBytes(path));
    }

    public static int DeviceIndex(Engine engine, Recipe options)
    {
        int index = options.Device < 0
            ? Math.Max(0, Array.FindIndex(engine.Devices, s => s.EndsWith(" · 独显", StringComparison.Ordinal)))
            : options.Device;
        if (index >= engine.Devices.Length) throw new InvalidOperationException("找不到指定的显卡，请重新选择。");
        return index;
    }

    private static string Model(Recipe r) => r.Mode switch
    {
        Preset.Course => "realesr-animevideov3",
        Preset.Board => "models-se",
        Preset.Camera when r.Scale == 4 => "realesrgan-plus",
        _ => throw new InvalidDataException("当前模型不支持该倍率。")
    };

    public async Task<string> Fingerprint(Recipe r, CancellationToken ct)
    {
        var e = await Inspect(null, ct);
        var stem = r.Mode == Preset.Board
            ? $"realcugan/models-se/up{r.Scale}x-no-denoise"
            : $"realesrgan/{Model(r)}-x{r.Scale}";
        var hashes = new List<string> { e.Version, e.Directory, e.Devices[DeviceIndex(e, r)] };
        foreach (var name in new[] { "video2x.exe", "libvideo2x.dll", "models/" + stem + ".bin", "models/" + stem + ".param" })
        {
            var path = Path.Combine(e.Directory, name);
            if (!File.Exists(path)) throw new InvalidOperationException("工具不完整，缺少 " + name);
            await using var fs = File.OpenRead(path);
            hashes.Add(Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)));
        }
        return string.Join('|', hashes);
    }

    public async Task<double> Encode(Engine engine, Recipe recipe, string input, string output,
        IProgress<Reading> progress, CancellationToken ct)
    {
        var device = engine.Devices[DeviceIndex(engine, recipe)].Split('.')[0];
        var board = recipe.Mode == Preset.Board;
        var args = new List<string> { "-i", input, "-o", output, "-d", device,
            "-p", board ? "realcugan" : "realesrgan", board ? "--realcugan-model" : "--realesrgan-model",
            Model(recipe), "-s", recipe.Scale.ToString(), "--no-copy-streams", "--pix-fmt", "yuv420p",
            "-c", recipe.Hevc ? "libx265" : "libx264", "-e", "preset=fast", "-e",
            "crf=" + (recipe.Quality switch { 1 => "16", 2 => "24", _ => "19" }) };
        if (board) args.AddRange(["-n", "0"]);
        var clock = Stopwatch.StartNew();
        double last = 0, speed = 0;
        await Invoke(engine.Directory, args, line =>
        {
            var m = Frame.Match(line);
            if (!m.Success || !double.TryParse(m.Groups[1].Value, out var n) ||
                !double.TryParse(m.Groups[2].Value, out var total)) return;
            if (clock.Elapsed.TotalMilliseconds - last < 240) return;
            last = clock.Elapsed.TotalMilliseconds;
            double.TryParse(m.Groups[3].Value, CultureInfo.InvariantCulture, out speed);
            progress.Report(new("优化中", total > 0 ? Math.Clamp(n / total, 0, .999) : 0, speed));
        }, ct);
        return speed;
    }

    private static async Task<string> Invoke(string path, List<string> args, Action<string>? line, CancellationToken ct)
    {
        var exe = Path.Combine(path, "video2x.exe");
        if (!File.Exists(exe)) throw new InvalidOperationException("找不到 video2x.exe，请在设置 → 外部工具中选择目录。");
        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = path, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new IOException("无法启动 Video2X。");
        async Task<string> Drain(StreamReader stream, Action<string>? receive)
        {
            var text = new StringBuilder();
            while (await stream.ReadLineAsync().ConfigureAwait(false) is { } value)
            {
                receive?.Invoke(value);
                if (text.Length < 16384) text.AppendLine(value);
            }
            return text.ToString();
        }
        var stdout = Drain(process.StandardOutput, line);
        var stderr = Drain(process.StandardError, null);
        try { await process.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync();
            await Task.WhenAll(stdout, stderr);
            throw;
        }
        var result = await stdout + await stderr;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Video2X 退出码 {process.ExitCode}，请检查显卡驱动、可用显存、模型和输入格式。");
        return result;
    }
}
