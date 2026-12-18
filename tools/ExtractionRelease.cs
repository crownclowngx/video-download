#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using VideoDownload.Core;
using VideoDownload.Infrastructure.Extraction;

// 只允许投放当前应用内嵌清单所锁的包。候选目录不直接加入进程搜索路径。
var data = LocalData.Default();
var release = new ExtractionRelease(data);
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; timeout.Cancel(); };
var token = timeout.Token;
try
{
    if (args is ["activate", var directory])
    {
        await release.Activate(Path.GetFullPath(directory), async (candidate, ct) =>
        {
            var scope = new ExtractionScope("Youtube", [
                "https://www.youtube.com/watch", "https://www.youtube.com/youtubei/",
                "https://www.youtube.com/s/player/", "https://www.youtube.com/iframe_api",
                "https://www.youtube.com/tv", "https://manifest.googlevideo.com/api/manifest/"
            ]) { UseLocalSystemProxy = true, AllowScriptRuntime = true };
            var item = await candidate.Item(scope, new("https://www.youtube.com/watch?v=DTi8wZ1a1TA"), ct);
            if (item.Id != "DTi8wZ1a1TA" || item.State != "not_live"
                || !item.Tracks.Any(t => !t.Protected && t.Protocol == "https"
                    && t.Video.StartsWith("avc1.") && t.Audio == "none")
                || !item.Tracks.Any(t => !t.Protected && t.Protocol == "https"
                    && t.Audio == "mp4a.40.2" && t.Video == "none"))
                throw new InvalidDataException("公开元数据回归未通过。");
        },token);
    }
    else if (args is ["rollback"])
        await release.Rollback(token);
    else if (args is not ["status"])
        throw new InvalidOperationException("用法 status | activate <候选目录> | rollback");
    var tools = ExtractionTools.Default(data);
    using var pipe = new ProcessChannel(tools.Prepare,TimeSpan.FromSeconds(60));
    Console.WriteLine(await new MediaExtractor(pipe).Probe(token));
    Console.WriteLine(Path.GetFileName((await tools.Prepare(token)).WorkingDirectory));
}
catch (Exception e)
{
    Console.Error.WriteLine(e is ExtractionException or InvalidOperationException or InvalidDataException
        ? e.Message : "无法完成操作，请核对安装位置、权限与运行环境。");
    Environment.ExitCode = 1;
}
