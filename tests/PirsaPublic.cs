#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Security.Cryptography;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Providers.Pirsa;

// 默认预检两个公开入口。--download 通过队列保存并校验，退出时清理临时工作区。
var folder = Directory.CreateTempSubdirectory("shiliu-pirsa-");
try
{
    var data = new LocalData(folder.FullName);
    var workspace = new Workspace(new WorkspaceFile(data), new OutputStorage());
    workspace.Data.MediaToolDirectory = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
        ?? LocalData.Default().Location("tools/8.1.2");
    using var site = new PirsaSite(new Bandwidth(), new MediaTools(data, workspace.Preferences));
    var sites = new Sites([site], [], new InputRouting(WebInputs.Candidates));
    var resolver = new InputResolver(sites);
    var queue = new DownloadQueue(sites, workspace, new TemporaryCleanup(workspace, new TemporaryDirectory()));
    foreach (var url in new[] { "https://pdf.pirsa.org/files/26100122.pdf", "https://pirsa.org/26100122" })
    {
        var result = await resolver.Resolve(resolver.Prepare(url).Single(), default);
        if (result is not ResolvedInput { Catalog: var catalog })
            throw new InvalidDataException("解析失败 " + result);
        var check = await Preflight.Check(new(catalog), folder.FullName, sites, workspace, default);
        if (check.Ready.Count != 1 || check.KnownBytes <= 0)
            throw new InvalidDataException("预检失败 " + string.Join(" ", check.Problems));
        Console.WriteLine($"PASS {catalog.Title} {check.KnownBytes} bytes");
        if (!args.Contains("--download")) continue;

        var entry = new Entry(check.Ready.Single().Output);
        workspace.Data.Jobs.Add(new() { Title = catalog.Title, Site = site.Id, Source = catalog.Source,
            Directory = folder.FullName, Files = [entry] });
        queue.Pump();
        var started = DateTime.UtcNow;
        while (!queue.Idle)
        {
            await Task.Delay(500);
            if (DateTime.UtcNow - started > TimeSpan.FromMinutes(30)) queue.Shutdown();
        }
        if (entry.State != Status.Completed || entry.Length != check.KnownBytes
            || new FileInfo(entry.Output.Path).Length != entry.Length)
            throw new InvalidDataException("发布失败 " + entry.Error);
        await using var file = File.OpenRead(entry.Output.Path);
        Console.WriteLine($"PASS 发布 {Path.GetFileName(file.Name)} {Convert.ToHexString(await SHA256.HashDataAsync(file))}");
    }
}
finally { folder.Delete(true); }
