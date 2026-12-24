#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Diagnostics;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Providers.Xiaohongshu;

// 只从标准输入读取分享地址。独立临时工作区，结束时注销测试身份并清理成品。
if (args is not (["--guest"] or ["--login"] or ["--restart"] or ["--signed"] or ["--restore"]))
    throw new ArgumentException("需要 --guest、--login 或 --restart");
if (args is ["--signed"] or ["--restore"])
{
    Console.InputEncoding = System.Text.Encoding.UTF8;
    Console.OutputEncoding = System.Text.Encoding.UTF8;
}
var input = Console.ReadLine() ?? throw new ArgumentException("请从标准输入提供笔记地址。");
if (args is ["--restart"])
{
    var shared = Directory.CreateTempSubdirectory("shiliu-xhs-verify-");
    try
    {
        foreach (var mode in new[] { "--signed", "--restore" })
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true,
                StandardInputEncoding = new System.Text.UTF8Encoding(false), StandardOutputEncoding = System.Text.Encoding.UTF8
            };
            if (Path.GetFileNameWithoutExtension(start.FileName) == "dotnet")
                start.ArgumentList.Add(typeof(Program).Assembly.Location);
            start.ArgumentList.Add(mode);
            start.Environment["SHILIU_XHS_VERIFY"] = shared.Name;
            using var child = Process.Start(start)!;
            await child.StandardInput.WriteLineAsync(input);
            child.StandardInput.Close();
            while (await child.StandardOutput.ReadLineAsync() is { } line)
                Console.WriteLine(line);
            await child.WaitForExitAsync();
            Console.WriteLine($"{mode} 进程 {child.Id} 已退出，返回 {child.ExitCode}");
            if (child.ExitCode != 0) Environment.ExitCode = 1;
            if (mode == "--signed" && !File.Exists(Path.Combine(shared.FullName, "xiaohongshu.session")))
            {
                Console.WriteLine("未产生可恢复的测试会话，跳过新进程验证。");
                Environment.ExitCode = 1;
                break;
            }
        }
    }
    finally { shared.Delete(true); }
    return;
}
var temp = Directory.CreateTempSubdirectory("shiliu-xhs-");
try
{
    var data = new LocalData(temp.FullName);
    var tools = ExtractionTools.Default(LocalData.Default());
    using var channel = new ProcessChannel(tools.Prepare, TimeSpan.FromSeconds(45));
    var budget = new Bandwidth();
    using var links = new XiaohongshuLinks(budget);
    var accountData = data;
    if (args is ["--signed"] or ["--restore"])
    {
        var name = Environment.GetEnvironmentVariable("SHILIU_XHS_VERIFY");
        if (name == null || !name.StartsWith("shiliu-xhs-verify-") || Path.GetFileName(name) != name)
            throw new InvalidOperationException("缺少临时验证目录。");
        accountData = new LocalData(Path.Combine(Path.GetTempPath(), name));
    }
    var account = new XiaohongshuAccount(accountData, channel, links);
    var workspace = new Workspace(new WorkspaceFile(data), new OutputStorage());
    workspace.Data.MediaToolDirectory = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
        ?? LocalData.Default().Location("tools/8.1.2");
    using var site = new XiaohongshuSite(links, account, new MediaExtractor(channel), budget, new(data, workspace.Preferences), workspace.Storage);
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(12));
    var ct = timeout.Token;
    try
    {
        if (!site.Matches(input)) throw new InvalidDataException("不是小红书笔记链接。");
        if (args is ["--login"] or ["--signed"])
        {
            await account.Login(new Progress<LoginStep>(s => Console.WriteLine(s.Message)), ct);
            Console.WriteLine("PASS 官网身份复验");
        }
        if (args is ["--restore"])
        {
            if (account.Account == null || !await account.Validate(ct))
                throw new InvalidDataException("重启后身份未通过官网复验。");
            Console.WriteLine("PASS 新进程从密文恢复并通过官网复验，未打开浏览器");
        }
        var catalog = await site.Resolve(input, ct);
        Console.WriteLine("PASS 取得点播候选");
        var selection = new Selection(catalog);
        var sites = new Sites([site], [account]);
        var plan = await Preflight.Check(selection, temp.FullName, sites, workspace, ct);
        if (plan.Ready.Count != 1) throw new InvalidDataException("点播预检未通过。");
        Console.WriteLine($"PASS 预检 {plan.KnownBytes} bytes");
        var entry = new Entry(plan.Ready.Single().Output);
        workspace.Data.Jobs.Add(new() { Title = catalog.Title, Site = site.Id, Source = catalog.Source,
            Directory = temp.FullName, Files = [entry] });
        var queue = new DownloadQueue(sites, workspace, new TemporaryCleanup(workspace, new TemporaryDirectory()));
        queue.Pump();
        while (!queue.Idle)
        {
            if (ct.IsCancellationRequested) queue.Shutdown();
            await Task.Delay(300);
        }
        if (entry.State != Status.Completed || entry.Length <= 0 || new FileInfo(entry.Output.Path).Length != entry.Length)
            throw new InvalidDataException($"发布失败 {entry.State}");
        if (args is not ["--guest"] && account.Account == null)
            throw new InvalidDataException("下载期间已切换为访客，不能算作登录下载。");
        Console.WriteLine($"PASS 队列完成 MP4 校验及发布 {entry.Length} bytes");
        if (args is ["--signed"] && !File.Exists(accountData.Location("xiaohongshu.session")))
            throw new InvalidDataException("官网仅提供临时会话，不能重启复验。");
    }
    catch (Exception e)
    {
        Console.WriteLine(e.GetType().Name + " " + (e is ExtractionException or LoginRequired or InvalidDataException
            or InvalidOperationException or SitePauseRequired ? LocalData.Reason(e) : "测试未完成"));
        Environment.ExitCode = 1;
    }
    finally { if (args is not ["--signed"]) account.Logout(); }
}
finally { temp.Delete(true); }
