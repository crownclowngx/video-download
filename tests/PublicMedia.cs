#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Diagnostics;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Providers.Bilibili;

// 仅使用访客身份。显式传入公开样本，测试结束即清理本次生成的媒体。
if (args.Length == 0)
    throw new ArgumentException("请指定公开样本链接或编号。");
var folder = Directory.CreateTempSubdirectory("shiliu-public-");
try
{
    var data = new LocalData(folder.FullName);
    var workspace = new Workspace(new WorkspaceFile(data), new OutputStorage());
    workspace.Data.MediaToolDirectory = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
        ?? LocalData.Default().Location("tools/8.1.2");
    if (!MediaTools.HasPair(workspace.Data.MediaToolDirectory))
        throw new InvalidOperationException("请指定 SHILIU_FFMPEG_DIR。");
    using var api = new BiliApi();
    var site = new BiliSite(api, new BiliCatalog(api), new BiliTransfer(api, new Bandwidth(), new OutputStorage()), new MediaTools(data, workspace.Preferences));
    foreach (var input in args.Where(value => !value.StartsWith("--")))
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = timeout.Token;
        Console.WriteLine($"样本 {Array.IndexOf(args, input) + 1}");
        var watch = Stopwatch.StartNew();
        try
        {
            var catalog = await site.Resolve(input, ct);
            Console.WriteLine($"目录 {catalog.Root.Children.Count}，首屏 {watch.ElapsedMilliseconds} ms，后续页 {catalog.Root.HasMore}");
            if (args.Contains("--catalog"))
            {
                Console.WriteLine($"已定位 {catalog.Root.Walk().Count(node => node.File?.Media == true)} 个媒体文件");
                continue;
            }
            var focus = catalog.Root.Walk().First(n => n.Id == catalog.Focus);
            var resource = focus.Walk().FirstOrDefault(n => n.File?.Media == true)?.File;
            if (resource == null)
                throw new InvalidOperationException("当前定位没有可直接验证的媒体。");
            var options = resource.Profile!.Defaults;
            var info = await site.Inspect(resource, options, ct);
            if (info.Access is not (Access.Allowed or Access.Suggested))
                throw new InvalidOperationException(info.Message);
            var work = folder.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName;
            var target = Path.Combine(work, "finished." + (info.Extension ?? resource.Extension));
            var progress = new MonitorProgress();
            await site.Download(new(resource.Reference, target, options), work, false, progress, ct);
            Console.WriteLine($"PASS {Path.GetExtension(target)} {new FileInfo(target).Length} bytes, {watch.Elapsed}, 恢复方式 {string.Join(',', progress.Modes)}");
        }
        catch (Exception error)
        {
            Console.WriteLine("待验 " + LocalData.Reason(error));
            Environment.ExitCode = 1;
        }
    }
}
finally
{
    folder.Delete(true);
}

sealed class MonitorProgress : IProgress<Transfer>
{
    public readonly HashSet<Recovery> Modes = [];
    public void Report(Transfer value) => Modes.Add(value.Recovery);
}
