#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using VideoDownload.Core;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Providers.Bimsa;

// 默认只做访客预检。--download 经真实队列下载一个文件，验证发布后清理临时工作区。
var folder = Directory.CreateTempSubdirectory("shiliu-bimsa-public-");
try
{
    var data = new LocalData(folder.FullName);
    var workspace = new Workspace(data);
    workspace.Data.MediaToolDirectory = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
        ?? LocalData.Default().Location("tools/8.1.2");
    using var client = new BimsaClient(new Bandwidth());
    var site = new BimsaSite(client, new MediaTools(data, workspace));
    var sites = new Sites([site], []);
    var input = args.FirstOrDefault(x => x.StartsWith("https://")) ?? "https://bimsa.net/bimsavideo.html?id=88850.mp4";
    var catalog = await site.Resolve(input, default);
    var check = await Preflight.Check(new(catalog), folder.FullName, sites, workspace, default);
    if (check.Ready.Count != 1 || check.KnownBytes <= 0)
        throw new InvalidDataException("单文件预检失败 " + string.Join(" ", check.Problems));
    Console.WriteLine($"PASS {catalog.Title} {check.KnownBytes} bytes");
    if (!args.Contains("--download")) return;

    var entry = new Entry(check.Ready.Single().Output);
    var queue = new DownloadQueue(sites, workspace, new TemporaryCleanup(workspace));
    queue.Jobs.Add(new() { Title = catalog.Title, Site = site.Id, Source = catalog.Source,
        Directory = folder.FullName, Files = [entry] });
    queue.Pump();
    var started = DateTime.UtcNow;
    while (!queue.Idle || queue.Jobs.Single().Finished == null && entry.State == Status.Completed)
    {
        await Task.Delay(500);
        if (DateTime.UtcNow - started > TimeSpan.FromMinutes(30)) queue.Shutdown();
    }
    if (entry.State != Status.Completed || entry.Length != check.KnownBytes
        || new FileInfo(entry.Output.Path).Length != check.KnownBytes)
        throw new InvalidDataException("发布失败 " + entry.Error);
    Console.WriteLine($"PASS 完整下载、文件校验和队列发布 {entry.Length} bytes");
}
finally { folder.Delete(true); }
