using System.IO.Compression;

namespace VideoDownload.Infrastructure.Extraction;

/// <summary>应用锁定的版本才可投放。新锁使用独立指针，旧应用仍能回到自己的版本。</summary>
public sealed class ExtractionRelease(LocalData data)
{
    private sealed record State(Guid? Active, Guid? Previous);
    private static string Root(LocalData data) => data.Location(Path.Combine("tools", "extraction"));
    internal static string Folder(LocalData data, Guid? installation) => Path.Combine(Root(data),
        ExtractionTools.Bundle + (installation == null ? "" : "-" + installation.Value.ToString("N")));
    private static string Pointer(LocalData data) => Folder(data,null) + ".active.json";
    private static State Read(LocalData data)
    {
        var file = Pointer(data);
        if (!File.Exists(file)) return new(null,null);
        try
        {
            using var stream = File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<State>(stream) ?? throw new JsonException();
        }
        catch (JsonException) { throw new ExtractionException(ExtractionError.Integrity); }
    }
    internal static string Current(LocalData data) => Folder(data,Read(data).Active);

    public async Task Activate(string candidate, Func<IMediaExtractor,CancellationToken,Task> regression,
        CancellationToken ct)
    {
        using var lease = Lock();
        var prior = Read(data);
        // 首次安装沿用 Extraction.ps1。切换前确保回退目标仍是本应用可启动的锁定包。
        var previous = Tools(Folder(data,prior.Active));
        using (var active = new ProcessChannel(previous.Prepare,TimeSpan.FromSeconds(60)))
            await new MediaExtractor(active).Probe(ct);
        var id = Guid.NewGuid();
        var folder = Folder(data,id);
        Directory.CreateDirectory(folder);
        try
        {
            await Stage(candidate,folder,regression,ct);
            ct.ThrowIfCancellationRequested();
            LocalData.Atomic(Pointer(data), JsonSerializer.SerializeToUtf8Bytes(new State(id,prior.Active)));
        }
        catch
        {
            // 只清理由本次创建且尚未切换的副本，不遍历其他版本或用户指定的候选目录。
            try
            {
                foreach (var file in Packages()) File.Delete(Path.Combine(folder,file));
                Directory.Delete(folder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private static string[] Packages() => [
        $"yt_dlp-{ExtractionTools.Resolver}-py3-none-any.whl",
        $"yt_dlp_ejs-{ExtractionTools.Scripts}-py3-none-any.whl"
    ];

    private static async Task Stage(string candidate, string folder,
        Func<IMediaExtractor,CancellationToken,Task> regression, CancellationToken ct)
    {
        foreach (var file in Packages())
        {
            ct.ThrowIfCancellationRequested();
            var input = Path.Combine(candidate,file);
            if (!File.Exists(input)) throw new ExtractionException(ExtractionError.Missing);
            File.Copy(input, Path.Combine(folder,file));
        }
        // 摘要校验先于打开压缩包和启动任何候选代码。
        var tools = Tools(folder);
        await tools.Prepare(ct);
        await VerifyMetadata(folder, WheelSet.Baseline, ct);
        using var channel = new ProcessChannel(tools.Prepare,TimeSpan.FromSeconds(60));
        var extractor = new MediaExtractor(channel);
        await extractor.Probe(ct);
        await regression(extractor,ct);
    }

    internal static async Task VerifyMetadata(string folder, WheelSet packages, CancellationToken ct)
    {
        foreach (var (file, _) in packages.Files())
        {
            using var zip = ZipFile.OpenRead(Path.Combine(folder,file));
            var scripts = file.StartsWith("yt_dlp_ejs-", StringComparison.Ordinal);
            var metadata = file[..^"-py3-none-any.whl".Length] + ".dist-info/";
            if (zip.GetEntry(metadata + "licenses/LICENSE") is not { Length: > 0 }
                || zip.GetEntry(metadata + "METADATA") is not { } entry)
                throw new ExtractionException(ExtractionError.Integrity);
            using var reader = new StreamReader(entry.Open());
            var headers = new HashSet<string>(StringComparer.Ordinal);
            while (await reader.ReadLineAsync(ct) is { Length: > 0 } line) headers.Add(line);
            if (!headers.Contains(scripts ? "Name: yt-dlp-ejs" : "Name: yt-dlp")
                || !headers.Contains("Version: " + (scripts ? packages.Scripts : packages.Resolver))
                || !headers.Contains(scripts ? "Project-URL: Source, https://github.com/yt-dlp/ejs"
                    : "Project-URL: Repository, https://github.com/yt-dlp/yt-dlp")
                || !headers.Contains(scripts ? "License-Expression: Unlicense AND MIT AND ISC"
                    : "License-Expression: Unlicense"))
                throw new ExtractionException(ExtractionError.Integrity);
        }
    }

    public async Task Rollback(CancellationToken ct)
    {
        using var lease = Lock();
        if (!File.Exists(Pointer(data))) throw new InvalidOperationException("没有可回退的安装记录。");
        var state = Read(data);
        var tools = Tools(Folder(data,state.Previous));
        using var channel = new ProcessChannel(tools.Prepare,TimeSpan.FromSeconds(60));
        await new MediaExtractor(channel).Probe(ct);
        ct.ThrowIfCancellationRequested();
        LocalData.Atomic(Pointer(data),JsonSerializer.SerializeToUtf8Bytes(new State(state.Previous,state.Active)));
    }

    private static ExtractionTools Tools(string folder) =>
        new(folder,ExtractionTools.PythonPath,ExtractionTools.NodePath);

    private FileStream Lock()
    {
        Directory.CreateDirectory(Root(data));
        return File.Open(Pointer(data) + ".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
    }
}
