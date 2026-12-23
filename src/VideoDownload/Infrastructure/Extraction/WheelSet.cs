using System.Text.RegularExpressions;

namespace VideoDownload.Infrastructure.Extraction;

internal sealed record WheelSet(string Resolver, string Scripts, string ResolverHash, string ScriptsHash)
{
    internal static readonly WheelSet Baseline = Load();

    private static WheelSet Load()
    {
        using var pins = new StreamReader(typeof(WheelSet).Assembly.GetManifestResourceStream("extraction.pins")!);
        string Hash(string name, string version)
        {
            var prefix = $"{name}=={version} --hash=sha256:";
            var line = pins.ReadLine();
            return line?.StartsWith(prefix, StringComparison.Ordinal) == true
                ? line[prefix.Length..] : throw new ExtractionException(ExtractionError.Integrity);
        }
        return new(ExtractionTools.Resolver, ExtractionTools.Scripts,
            Hash("yt-dlp", ExtractionTools.Resolver), Hash("yt-dlp-ejs", ExtractionTools.Scripts));
    }

    internal static bool ValidVersions(string? resolver, string? scripts) =>
        resolver != null && Regex.IsMatch(resolver, @"\A20[0-9]{2}\.[0-9]{1,2}\.[0-9]{1,2}\z")
        && scripts != null && Regex.IsMatch(scripts, @"\A[0-9]{1,4}(\.[0-9]{1,4}){2}\z");

    internal (string Name, string Hash)[] Files()
    {
        if (!ValidVersions(Resolver, Scripts)) throw new ExtractionException(ExtractionError.Version);
        return [($"yt_dlp-{Resolver}-py3-none-any.whl", ResolverHash),
                ($"yt_dlp_ejs-{Scripts}-py3-none-any.whl", ScriptsHash)];
    }
}

/// <summary>目录选择只影响解析工具。用户目录内的清单不能授权替换运行时。</summary>
internal sealed class ExtractionRuntime(LocalData data, string? portable)
{
    public string Root => portable ?? data.Location(Path.Combine("tools", "extraction"));
    public string Baseline => portable == null ? ExtractionRelease.Current(data)
        : Path.Combine(portable, "packages", ExtractionTools.Bundle);

    private static readonly Dictionary<string,string> Pins = Load();
    private static Dictionary<string,string> Load()
    {
        using var stream = typeof(ExtractionRuntime).Assembly.GetManifestResourceStream("extraction.runtime")!;
        return JsonSerializer.Deserialize<Dictionary<string,string>>(stream)!;
    }

    public async Task<ExtractionTools> Resolve(string folder, WheelSet packages, CancellationToken ct)
    {
        var python = ExtractionTools.PythonPath;
        var node = ExtractionTools.NodePath;
        if (portable != null)
        {
            if (!Path.IsPathFullyQualified(portable)) throw new ExtractionException(ExtractionError.Missing);
            python = Path.Combine(portable, "python", "python.exe");
            node = Path.Combine(portable, "node", "node.exe");
            foreach (var group in new[] { "python", "node" })
            {
                var directory = Path.Combine(portable, group);
                if (!Directory.Exists(directory)) throw new ExtractionException(ExtractionError.Missing);
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    var name = group + "/" + Path.GetFileName(entry);
                    if (!Pins.ContainsKey(name) && name != "node/LICENSE")
                        throw new ExtractionException(ExtractionError.Integrity);
                }
            }
            foreach (var pin in Pins)
                await ExtractionTools.Verify(Path.Combine(portable, pin.Key), pin.Value, ct);
        }
        return new(folder, python, node) { Packages = packages };
    }
}
