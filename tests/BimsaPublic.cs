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
    var workspace = new Workspace(new WorkspaceFile(data), new OutputStorage());
    workspace.Data.MediaToolDirectory = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
        ?? LocalData.Default().Location("tools/8.1.2");
    using var client = new BimsaClient(new Bandwidth());
    var site = new BimsaSite(client, new MediaTools(data, workspace.Preferences));
    var sites = new Sites([site], []);
    var input = args.FirstOrDefault(x => x.StartsWith("https://")) ?? "https://bimsa.net/bimsavideo.html?id=88850.mp4";
    var catalog = await site.Resolve(input, default);
    var selection = new Selection(catalog);
    var plan = selection.Plan(folder.FullName);
    if (catalog.Root.Children.Count > 0)
    {
        int Count(string type) => plan.Count(x => x.Node.File!.TypeId == type);
        var empty = catalog.Root.Walk().Count(n => n.File == null && n.Children.Count == 0);
        Console.WriteLine($"{catalog.Title} 综合 {Count("overview")} 视频 {Count("video")} 课件 {Count("note")} 不可选 {empty}");
        if (Count("overview") != 1 || plan.Select(x => x.Output.Path).Distinct().Count() != plan.Count)
            throw new InvalidDataException("活动目录缺少综合资料或文件重名。");
        if (catalog.Root.File == null && !args.Contains("--all")) selection.Select("overview");
    }
    var check = await Preflight.Check(selection, folder.FullName, sites, workspace, default);
    if (check.Ready.Count != selection.Plan(folder.FullName).Count || check.KnownBytes <= 0)
        throw new InvalidDataException("预检失败 " + string.Join(" ", check.Problems));
    Console.WriteLine($"PASS {catalog.Title} {check.KnownBytes} bytes");
    if (!args.Contains("--download")) return;

    var target = check.Ready.Single(x => x.Node.Id == (catalog.Root.File == null ? "overview" : catalog.Root.Id));
    var entry = new Entry(target.Output);
    var expected = target.Node.File!.TypeId == "overview"
        ? (await site.Preview(target.Node.File, entry.Output.Options, default))!.Text : null;
    var queue = new DownloadQueue(sites, workspace, new TemporaryCleanup(workspace, new TemporaryDirectory()));
    workspace.Data.Jobs.Add(new() { Title = catalog.Title, Site = site.Id, Source = catalog.Source,
        Directory = folder.FullName, Files = [entry] });
    queue.Pump();
    var started = DateTime.UtcNow;
    while (!queue.Idle || queue.Jobs.Single().Finished == null && entry.State == Status.Completed)
    {
        await Task.Delay(500);
        if (DateTime.UtcNow - started > TimeSpan.FromMinutes(30)) queue.Shutdown();
    }
    if (entry.State != Status.Completed || new FileInfo(entry.Output.Path).Length != entry.Length
        || check.Ready.Count == 1 && entry.Length != check.KnownBytes
        || expected != null && File.ReadAllText(entry.Output.Path) != expected)
        throw new InvalidDataException("发布失败 " + entry.Error);
    if (expected != null && Array.IndexOf(args, "--save-overview") is var i && i >= 0)
        File.Copy(entry.Output.Path, args[i + 1]);
    Console.WriteLine($"PASS 完整下载、文件校验和队列发布 {entry.Length} bytes");
}
finally { folder.Delete(true); }
