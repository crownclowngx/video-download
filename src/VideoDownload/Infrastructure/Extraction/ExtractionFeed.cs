using System.Text.RegularExpressions;

namespace VideoDownload.Infrastructure.Extraction;

/// <summary>仅信任 PyPI 稳定发行元数据。检查时不执行包，也不接受清单提供的任意下载站点。</summary>
internal sealed class ExtractionFeed(HttpClient http)
{
    internal sealed record Offer(WheelSet Packages, Uri Resolver, Uri Scripts);

    internal async Task<Offer> Latest(CancellationToken ct)
    {
        using var release = await Metadata("yt-dlp", ct);
        var info = release.RootElement.GetProperty("info");
        var version = info.GetProperty("version").GetString();
        var scripts = info.GetProperty("requires_dist").EnumerateArray()
            .Select(d => Regex.Match(d.GetString() ?? "", @"^yt-dlp-ejs\s*==\s*([0-9.]+)\s*(?:;|$)"))
            .Where(m => m.Success).Select(m => m.Groups[1].Value).Distinct().SingleOrDefault();
        if (!WheelSet.ValidVersions(version, scripts)) throw new ExtractionException(ExtractionError.Version);
        using var ejs = await Metadata($"yt-dlp-ejs/{scripts}", ct);
        var resolver = Artifact(release, "yt-dlp", version!);
        var script = Artifact(ejs, "yt-dlp-ejs", scripts!);
        return new(new(version!, scripts!, resolver.Hash, script.Hash), resolver.Address, script.Address);
    }

    private async Task<JsonDocument> Metadata(string path, CancellationToken ct)
    {
        var bytes = await http.GetByteArrayAsync($"https://pypi.org/pypi/{path}/json", ct);
        return JsonDocument.Parse(bytes, new() { MaxDepth = 24 });
    }

    private static (Uri Address, string Hash) Artifact(JsonDocument document, string name, string version)
    {
        var info = document.RootElement.GetProperty("info");
        var file = $"{name.Replace('-', '_')}-{version}-py3-none-any.whl";
        if (info.GetProperty("name").GetString() != name || info.GetProperty("version").GetString() != version)
            throw new ExtractionException(ExtractionError.Integrity);
        foreach (var item in document.RootElement.GetProperty("urls").EnumerateArray())
        {
            if (item.GetProperty("filename").GetString() != file || item.GetProperty("yanked").GetBoolean()
                || item.GetProperty("packagetype").GetString() != "bdist_wheel") continue;
            var digest = item.GetProperty("digests").GetProperty("sha256").GetString();
            if (digest is { Length: 64 } && digest.All(char.IsAsciiHexDigit)
                && Uri.TryCreate(item.GetProperty("url").GetString(), UriKind.Absolute, out var address)
                && address is { Scheme: "https", Host: "files.pythonhosted.org", IsDefaultPort: true,
                    UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 }
                && address.AbsolutePath.StartsWith("/packages/", StringComparison.Ordinal)
                && address.Segments.Last() == file)
                return (address, digest.ToLowerInvariant());
        }
        throw new ExtractionException(ExtractionError.Integrity);
    }

    internal async Task Download(Offer offer, string folder, CancellationToken ct)
    {
        var urls = new[] { offer.Resolver, offer.Scripts };
        foreach (var (file, url) in offer.Packages.Files().Zip(urls))
        {
            var path = Path.Combine(folder, file.Name);
            var bytes = await http.GetByteArrayAsync(url, ct);
            await File.WriteAllBytesAsync(path, bytes, ct);
            await ExtractionTools.Verify(path, file.Hash, ct);
        }
        await ExtractionRelease.VerifyMetadata(folder, offer.Packages, ct);
    }
}
