#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Providers.YouTube;

var portable = args.FirstOrDefault(arg => !arg.StartsWith("--"));
var home = Directory.CreateTempSubdirectory("shiliu-tools-");
try
{
    var data = new LocalData(home.FullName);
    var baseline = portable != null ? Path.Combine(Path.GetFullPath(portable), "packages", ExtractionTools.Bundle)
        : (await ExtractionTools.Default(LocalData.Default()).Prepare(default)).WorkingDirectory;
    if (portable == null)
        FileSystemCopy(baseline, Directory.CreateDirectory(data.Location("tools/extraction/" + ExtractionTools.Bundle)).FullName);
    var bundled = portable == null ? null : Path.GetFullPath(portable);
    if (args.Contains("--online"))
    {
        using var online = new ExtractionManager(data, YouTubeSite.CheckRelease, bundled);
        var status = await online.Inspect(default);
        Console.WriteLine($"PASS {status.Versions} {status.Directory}");
        Console.WriteLine($"PASS PyPI {await online.Check(true, default)}");
        if (args.Contains("--public"))
        {
            await YouTubeSite.CheckRelease(new MediaExtractor(online), default);
            Console.WriteLine("PASS 便携版公开样本");
        }
        return;
    }
    await Exercise(data, baseline, bundled);
}
finally { home.Delete(true); }

static void FileSystemCopy(string from, string to)
{
    foreach (var path in Directory.GetFiles(from, "*.whl"))
        File.Copy(path, Path.Combine(to, Path.GetFileName(path)));
}

static async Task Exercise(LocalData data, string baseline, string? bundled)
{
    var feed = new FixtureFeed(baseline);
    var reject = false;
    using var manager = new ExtractionManager(data, async (candidate, ct) =>
    {
        if (reject) throw new InvalidDataException();
        await candidate.Probe(ct);
    }, bundled, feed);
    var original = await manager.Inspect(default);
    static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
        Console.WriteLine("PASS " + name);
    }
    static async Task Reject<T>(Func<Task> run) where T : Exception
    {
        try { await run(); throw new Exception("意外接受无效操作"); }
        catch (T) { }
    }
    if (bundled != null)
    {
        await manager.Select(bundled, default);
        using var restarted = new ExtractionManager(data, (_,_) => Task.CompletedTask, bundled);
        Check((await restarted.Inspect(default)).Custom, "手动选择保存并在重启后恢复");
        await manager.Select(null, default);
    }
    await Reject<ExtractionException>(() => manager.Select(data.Location("missing"), default));
    Check(!(await manager.Inspect(default)).Custom, "拒绝残缺目录，保留自动设置");
    feed.WrongHost = true;
    await Reject<ExtractionException>(() => manager.Check(true, default));
    feed.WrongHost = false;
    var update = await manager.Check(true, default);
    Check(update.NewerThan(original.Versions) && await manager.Check(false, default) == update, "检查更新、验证来源、按日缓存");
    feed.Damaged = true;
    await Reject<ExtractionException>(() => manager.Install(update, default));
    feed.Damaged = false;
    reject = true;
    await Reject<InvalidDataException>(() => manager.Install(update, default));
    reject = false;
    await Reject<OperationCanceledException>(() => manager.Install(update, new(true)));
    Check((await manager.Inspect(default)).Versions == original.Versions, "损坏、验收失败、取消均保留原版");
    await manager.Install(update, default);
    var first = await manager.Inspect(default);
    Check(first.Versions.Resolver == feed.Version && first.Previous != null, "安装候选并握手");
    await manager.Rollback(default);
    Check((await manager.Inspect(default)).Versions == original.Versions, "一键回滚基线");
    await manager.Rollback(default);
    foreach (var version in new[] { "2098.2.2", "2098.3.3" })
    {
        feed.Next(version);
        await manager.Install(await manager.Check(true, default), default);
    }
    using (File.OpenRead(Path.Combine(first.PackageDirectory,".lease")))
        Check(manager.Clean() == 0, "清理跳过在途版本");
    Check(manager.Clean() == 1 && !Directory.Exists(first.PackageDirectory), "仅清理已退役版本");
    await manager.Rollback(default);
    Check((await new MediaExtractor(manager).Probe(default)).Resolver == "2098.2.2", "保留上一版，生产通道按新指针启动");
    var previous = Directory.GetDirectories(Path.GetDirectoryName(first.PackageDirectory)!)
        .Single(path => File.Exists(Path.Combine(path,"yt_dlp-2098.3.3-py3-none-any.whl")));
    File.WriteAllText(Path.Combine(previous, "yt_dlp-2098.3.3-py3-none-any.whl"), "corrupt");
    await Reject<ExtractionException>(() => manager.Rollback(default));
    Check((await manager.Inspect(default)).Versions.Resolver == "2098.2.2", "回滚目标损坏不覆盖活动版本");
}

// 使用本机已锁定的真实包，在内存中替换版本号，所有安装只写测试私有目录。
sealed class FixtureFeed : HttpMessageHandler
{
    private readonly string baseline;
    private readonly byte[] scripts;
    private byte[] resolver = [];
    public string Version { get; private set; } = "";
    public bool WrongHost, Damaged;
    public FixtureFeed(string baseline)
    {
        this.baseline = baseline;
        scripts = File.ReadAllBytes(Directory.GetFiles(baseline, "yt_dlp_ejs-*.whl").Single());
        Next("2098.1.1");
    }
    public void Next(string version)
    {
        Version = version;
        using var stream = new MemoryStream();
        using var original = ZipFile.OpenRead(Directory.GetFiles(baseline, "yt_dlp-*.whl").Single());
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            foreach (var entry in original.Entries)
            {
                var name = entry.FullName.Replace(ExtractionTools.Resolver, version);
                using var source = entry.Open();
                using var dest = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                if (name == "yt_dlp/version.py" || name.EndsWith("/METADATA"))
                {
                    using var text = new StreamReader(source);
                    dest.Write(Encoding.UTF8.GetBytes(text.ReadToEnd().Replace(ExtractionTools.Resolver, version)));
                }
                else source.CopyTo(dest);
            }
        }
        resolver = stream.ToArray();
    }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!;
        var ejs = url.AbsolutePath.Contains("yt-dlp-ejs") || url.AbsolutePath.Contains("yt_dlp_ejs");
        var name = ejs ? "yt-dlp-ejs" : "yt-dlp";
        var version = ejs ? ExtractionTools.Scripts : Version;
        var filename = name.Replace('-', '_') + "-" + version + "-py3-none-any.whl";
        var bytes = ejs ? scripts : resolver;
        var host = WrongHost ? "example.org" : "files.pythonhosted.org";
        var metadata = new {
            info = new { name, version, requires_dist = new[] { "yt-dlp-ejs==" + ExtractionTools.Scripts + "; extra == \"default\"" } },
            urls = new[] { new { filename, yanked = false, packagetype = "bdist_wheel",
                digests = new { sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) },
                url = $"https://{host}/packages/{filename}" } }
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
            Content = url.Host == "pypi.org" ? new StringContent(JsonSerializer.Serialize(metadata))
                : new ByteArrayContent(Damaged ? [0] : bytes)
        });
    }
}
