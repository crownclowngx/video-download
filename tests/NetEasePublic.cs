#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using VideoDownload.Core;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Providers.NetEase;
using VideoDownload.Providers.Study163;
using VideoDownload.Providers.Open163;

// 仅访客。默认只预检，显式指定 --download 后验证首个样本文件并清理。
var folder = Directory.CreateTempSubdirectory("shiliu-public-courses-");
try
{
    var data = new LocalData(folder.FullName);
    var workspace = new Workspace(new WorkspaceFile(data), new OutputStorage());
    workspace.Data.MediaToolDirectory = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
        ?? LocalData.Default().Location("tools/8.1.2");
    using var http = new CourseHttp(new Bandwidth());
    var transfer = new CourseTransfer(http, new MediaTools(data, workspace.Preferences));
    ISite open = new OpenSite(new OpenAccount(http, data), transfer);
    ISite study = new StudySite(new StudyAccount(http, data), transfer);
    foreach (var (site, input, count) in new[] {
        (open,"https://open.163.com/newview/movie/free?pid=EHE4FVNHS&mid=YHE4FVNII",24),
        (study,"https://study.163.com/course/introduction/1004987028.htm?lessonId=1284267257",82),
        (study,"https://study.163.com/course/introduction/1003050007.htm?lessonId=1003469025",4)
    })
    {
        if (args.Any(a => !a.StartsWith("--")) && !args.Contains(count.ToString()))
            continue;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = deadline.Token;
        try
        {
            var result = await site.Resolve(input, ct);
            var selection = new Selection(result);
            var resource = result.Root.Walk().Single(n => n.Id == result.Focus).File!;
            var actual = result.Root.Walk().Count(n => n.File != null);
            if (selection.Plan(folder.FullName).Count != 1 || actual != count)
                throw new InvalidDataException($"目录数量 {actual} 或初始定位与预期不符。");
            var options = new Options(Media: new(QualityLimit: 1));
            var info = await site.Inspect(resource, options, ct);
            if (info.Access != Access.Allowed)
                throw new InvalidOperationException(info.Message);
            Console.WriteLine($"{site.Name} {actual} 个视频，目标 {resource.Key}，{info.Media?.Qualities?.Length} 档。");
            if (!args.Contains("--download"))
                continue;
            var path = folder.CreateSubdirectory(count.ToString()).FullName;
            var output = new Output(resource.Reference, Path.Combine(path, "finished.mp4"), options);
            await site.Download(output, path, false, new Progress<Transfer>(), ct);
            Console.WriteLine($"校验通过 {new FileInfo(output.Path).Length} 字节");
        }
        catch (Exception e)
        {
            Console.WriteLine($"{site.Id}/{count} {e.GetType().Name} {LocalData.Reason(e)}");
            Environment.ExitCode = 1;
        }
    }
}
finally { folder.Delete(true); }
