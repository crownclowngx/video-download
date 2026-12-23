#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using VideoDownload.Core;
using VideoDownload.Providers.YouTube;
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
        await release.Activate(Path.GetFullPath(directory), YouTubeSite.CheckRelease, token);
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
