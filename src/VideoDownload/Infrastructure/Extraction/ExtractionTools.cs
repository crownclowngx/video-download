using System.Security.Cryptography;

namespace VideoDownload.Infrastructure.Extraction;

/// <summary>只在实际调用解析器时检查本次使用的固定版本。原有站点无需安装这些工具。</summary>
public sealed class ExtractionTools(string directory, string python, string node)
{
    public const string Resolver = "2026.12.12";
    public const string Scripts = "0.9.0";
    public const string Bundle = Resolver + "-ejs" + Scripts;

    public static ExtractionTools Default(LocalData data) => new(data);

    private readonly LocalData? releases;
    private ExtractionTools(LocalData data) : this(ExtractionRelease.Folder(data, null),
        PythonPath, NodePath) => releases = data;

    internal static string PythonPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Python", "Python313", "python.exe");
    internal static string NodePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");

    public async Task<ProcessStartInfo> Prepare(CancellationToken ct)
    {
        // 一次请求只读取一次指针。新版本准备、切换和回滚都不修改已启动进程的目录。
        var home = releases == null ? directory : ExtractionRelease.Current(releases);
        if (!Path.IsPathFullyQualified(home) || !Path.IsPathFullyQualified(python)
            || !Path.IsPathFullyQualified(node) || !File.Exists(python) || !File.Exists(node))
            throw new ExtractionException(ExtractionError.Missing);

        var assembly = typeof(ExtractionTools).Assembly;
        using var script = new StreamReader(assembly.GetManifestResourceStream("extraction.worker")!);
        using var notes = new StreamReader(assembly.GetManifestResourceStream("extraction.xiaohongshu")!);
        var start = new ProcessStartInfo(python)
        {
            WorkingDirectory = home,
            ArgumentList = { "-I", "-B", "-S", "-c", await notes.ReadToEndAsync(ct) + "\n" + await script.ReadToEndAsync(ct), node }
        };
        // 不从用户环境加载 Node 预执行脚本、代理配置、浏览器或其他下载工具。
        start.Environment.Clear();
        foreach (string key in new[] { "SystemRoot", "TEMP", "TMP" })
            if (Environment.GetEnvironmentVariable(key) is { } value)
                start.Environment[key] = value;
        start.Environment["PATH"] = Path.GetDirectoryName(node);
        start.Environment["YTDLP_NO_PLUGINS"] = "1";

        foreach (var package in Packages.Files())
        {
            var path = Path.Combine(home, package.Name);
            await Verify(path, package.Hash, ct);
            start.ArgumentList.Add(path);
        }
        return start;
    }

    internal WheelSet Packages { get; init; } = WheelSet.Baseline;

    internal static async Task Verify(string path, string digest, CancellationToken ct)
    {
        if (!File.Exists(path)) throw new ExtractionException(ExtractionError.Missing);
        await using var file = File.OpenRead(path);
        if (Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct)) != digest)
            throw new ExtractionException(ExtractionError.Integrity);
    }
}
