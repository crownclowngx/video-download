#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using Microsoft.Extensions.DependencyInjection;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Providers.DingTalk;

// 不接收真实链接或会话参数。只有用户在本机交互输入后才会启动浏览器。
if (args.Any(a => a != "--download") || Console.IsInputRedirected)
{
    Console.WriteLine("请在交互终端运行，仅可加 --download。未连接钉钉。");
    return;
}
Console.Write("输入一条获准保存的测试链接，直接回车退出 > ");
var raw = Console.ReadLine()?.Trim();
if (string.IsNullOrEmpty(raw)) return;
DingLink link;
try { link = DingLink.Parse(raw); }
catch (InvalidDataException) { Console.WriteLine("无法定位钉钉入口。"); return; }

var root = Directory.CreateTempSubdirectory("shiliu-ding-live-");
var data = new LocalData(root.FullName);
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(60));
var ct = stop.Token;
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
var workspace = new Workspace(new WorkspaceFile(data), new OutputStorage());
workspace.Data.MediaToolDirectory = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
    ?? LocalData.Default().Location("tools/8.1.2");
using var container = new ServiceCollection()
    .AddSingleton(data).AddSingleton<AppPreferences>(workspace.Preferences)
    .AddSingleton<ITransferBudget, Bandwidth>().AddSingleton(workspace.Storage)
    .AddSingleton(new MediaTools(data, workspace.Preferences))
    .AddDingTalk(link.Kind).AddSingleton<Sites>().BuildServiceProvider();
var sites = container.GetRequiredService<Sites>();
var auth = sites.Accounts.Values.Single();
var resolver = new InputResolver(sites);
try
{
    var request = resolver.Prepare(raw).Single();
    if (await resolver.Resolve(request, ct) is InputFailure { LoginSite: not null })
        await auth.Login(new Progress<LoginStep>(s => Console.WriteLine(s.Message)), ct);
    if (await resolver.Resolve(request, ct) is not ResolvedInput resolved)
        throw new InvalidDataException();
    var selection = new Selection(resolved.Catalog);
    await selection.ResolveSelected(ct);
    var save = args.Contains("--download");
    string directory = root.FullName;
    if (save)
    {
        Console.Write("测试输出目录，回车取消 > ");
        if (Console.ReadLine() is not { Length: > 0 } path) return;
        directory = Path.GetFullPath(path);
    }
    var plan = await Preflight.Check(selection, directory, sites, workspace, ct);
    Console.WriteLine($"入口 {link.Kind}，预检通过 {plan.Ready.Count}，问题 {plan.Problems.Count}。");
    if (plan.Ready.Count == 0 || plan.Problems.Count != 0) { Environment.ExitCode = 1; return; }
    if (!save) return;
    if (!MediaTools.HasPair(workspace.Preferences.MediaToolDirectory!)) throw new InvalidOperationException();
    Console.Write("已确认全部选中视频可保存并同意测试下载，输入 YES > ");
    if (Console.ReadLine() != "YES") return;
    var queue = new DownloadQueue(sites, workspace, new TemporaryCleanup(workspace, new TemporaryDirectory()));
    try
    {
        if (queue.CommitSelection(selection, plan, directory) != QueueResult.Applied)
            throw new InvalidOperationException();
        var job = queue.Jobs.Single();
        while (job.Files.Any(e => e.State == Status.Waiting))
        {
            var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Saved() { if (queue.Idle) idle.TrySetResult(); }
            queue.Changed += Saved;
            try
            {
                if (queue.StorageError != null) throw new IOException();
                queue.Pump();
                await idle.Task.WaitAsync(ct);
            }
            finally { queue.Changed -= Saved; }
        }
        Console.WriteLine($"已发布 {job.Files.Count(e => e.State == Status.Completed)} / {job.Files.Count}。");
        if (job.Files.Any(e => e.State != Status.Completed)) Environment.ExitCode = 1;
    }
    finally
    {
        queue.Shutdown();
        while (!queue.Idle) await Task.Delay(100);
    }
}
catch (OperationCanceledException) { Console.WriteLine("已取消。"); Environment.ExitCode = 1; }
catch (Exception e)
{
    Console.WriteLine($"本次未通过，失败类别 {e.GetType().Name}。详情不写入日志。");
    Environment.ExitCode = 1;
}
finally
{
    auth.Logout();
    root.Delete(true);
}
