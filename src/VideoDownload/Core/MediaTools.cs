using System.IO.Compression;
using System.Security.Cryptography;

namespace VideoDownload.Core;

/// <summary>
/// 媒体工具只处理本地输入，不接触平台 Cookie 或 CDN 地址。
/// 优先使用手动指定的目录，其次是应用旁的 tool。Windows 缺少工具时安装到用户目录。
/// </summary>
public sealed class MediaTools(LocalData data, Workspace workspace)
{
    // 升级时同时核对版本、来源和摘要。运行时不从下载源读取摘要作为信任依据。
    private const string Version = "8.1.2";
    private const string Hash = "db580001caa24ac104c8cb856cd113a87b0a443f7bdf47d8c12b1d740584a2ec";
    private readonly SemaphoreSlim gate = new(1);

    internal static string Tool(string directory, string name) =>
        Path.Combine(directory, OperatingSystem.IsWindows() ? name + ".exe" : name);

    public static bool HasPair(string directory) =>
        Path.IsPathFullyQualified(directory)
        && File.Exists(Tool(directory, "ffmpeg"))
        && File.Exists(Tool(directory, "ffprobe"));

    private string AutomaticDirectory()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "tool");
        if (HasPair(bundled))
            return bundled;
        return OperatingSystem.IsWindows() ? data.Location($"tools/{Version}") : "";
    }

    public string CurrentDirectory => workspace.Data.MediaToolDirectory ?? AutomaticDirectory();

    /// <summary>
    /// 多个下载任务可能同时首次用到工具。进入互斥区后再检查两个程序是否齐备，避免重复安装。
    /// </summary>
    public async Task<MediaSession> Ensure(IProgress<Transfer> progress, CancellationToken ct)
    {
        // 同一文件的合并和校验使用同一对工具。切换设置只影响后续启动的文件。
        var custom = workspace.Data.MediaToolDirectory;
        var directory = custom ?? AutomaticDirectory();
        var session = new MediaSession(directory);
        if (custom != null)
        {
            if (!HasPair(custom))
                throw new InvalidOperationException(
                    "指定的 FFmpeg 目录缺少 ffmpeg 或 ffprobe，请在设置中更换目录或恢复自动查找。"
                );
            return session;
        }
        if (!OperatingSystem.IsWindows())
            return session;
        await gate.WaitAsync(ct);
        try
        {
            if (HasPair(directory))
                return session;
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
                    await session.Run(name, ["-version"], ct);
                }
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
}

public sealed class MediaSession(string directory)
{
    /// <summary>
    /// ArgumentList 分隔每个参数，文件名中的空格无需拼接命令行。
    /// 同时读取输出和错误管道，避免进程写满管道后阻塞。取消时等待子进程释放文件句柄。
    /// </summary>
    internal async Task<string> Run(string name, List<string> args, CancellationToken ct)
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
    /// </summary>
    public async Task Mux(
        string[] inputs,
        bool segmented,
        string output,
        Options options,
        long seconds,
        CancellationToken ct
    )
    {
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
        if (options.Mode != MediaMode.Audio)
            args.AddRange(["-map", "0:v:0"]);
        if (options.Mode != MediaMode.Video)
            args.AddRange(["-map", !segmented && inputs.Length > 1 ? "1:a:0" : "0:a:0"]);
        args.AddRange(["-c", "copy", output]);
        await Run("ffmpeg", args, ct);
        // 正常退出不等于媒体完整。缺少所选轨道或时长偏差过大时保留输入，允许再次合并。
        var json = await Run(
            "ffprobe",
            [
                "-v",
                "error",
                "-show_entries",
                "stream=codec_type:format=duration",
                "-of",
                "json",
                output,
            ],
            ct
        );
        var probe = JsonNode.Parse(json)!;
        var kinds = probe["streams"]!.AsArray().Select(n => n?["codec_type"]?.ToString()).ToArray();
        if (
            new FileInfo(output).Length == 0
            || options.Mode != MediaMode.Audio && !kinds.Contains("video")
            || options.Mode != MediaMode.Video && !kinds.Contains("audio")
            || seconds > 0
                && (
                    !double.TryParse(
                        probe["format"]?["duration"]?.ToString(),
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var duration
                    )
                    || Math.Abs(duration - seconds) > Math.Max(4, seconds * .05)
                )
        )
            throw new InvalidDataException("成品轨道或时长与预期不符，已保留源文件。");
    }
}
