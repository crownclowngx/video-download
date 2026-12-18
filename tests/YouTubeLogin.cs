#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using Microsoft.Playwright;
using System.Diagnostics;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Providers.YouTube;

// 不读取日常浏览环境。仅显式在线测试使用用户授权的拾流账号。
if (args is ["--offline"])
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    var temp = Directory.CreateTempSubdirectory("shiliu-yt-store-");
    try
    {
        var local = new LocalData(temp.FullName);
        using var offline = new ProcessChannel(_ => throw new Exception(), TimeSpan.FromSeconds(1));
        using var store = new YouTubeLogin(local, offline);
        var path = local.Location("youtube.session");
        foreach (var (name, days, valid) in new[] { ("OTHER", 1, false), ("SID", -1, false), ("SID", 1, true) })
        {
            var raw = JsonSerializer.SerializeToUtf8Bytes(new[] {
                new { Name = name, Value = "fixture", Until = DateTime.UtcNow.AddDays(days) } });
            File.WriteAllBytes(path, ProtectedData.Protect(raw, "Shiliu/YouTube/v1"u8.ToArray(),
                DataProtectionScope.CurrentUser));
            using (var first = new YouTubeAccount(store))
                if ((first.Account != null) != valid) throw new Exception("会话筛选失败");
            if (File.Exists(path) != valid) throw new Exception("会话保留范围错误");
            using var second = new YouTubeAccount(store);
            if (valid && second.Account != "等待官网复验") throw new Exception("重开时错误信任本地状态");
            second.Logout();
            if (File.Exists(path) || second.Account != null) throw new Exception("退出清理失败");
        }
        Console.WriteLine("PASS 临时密文存储、白名单、过期、重开待验与退出清理");
    }
    finally { temp.Delete(true); }
    return;
}

if (args is ["--browser"])
{
    var dir = Directory.CreateTempSubdirectory("shiliu-yt-edge-");
    try
    {
        using var driver = await Playwright.CreateAsync();
        await using var context = await driver.Chromium.LaunchPersistentContextAsync(dir.FullName,
            new() { Channel = "msedge", Headless = true, Offline = true, ChromiumSandbox = true,
                ServiceWorkers = ServiceWorkerPolicy.Block, Timeout = 20000 });
        await context.AddCookiesAsync([new() { Name = "synthetic", Value = "fixture",
            Url = "https://accounts.google.com/" }]);
        if ((await context.CookiesAsync(["https://www.youtube.com/"])).Count != 0)
            throw new Exception("跨站点数据未隔离");
        Console.WriteLine("PASS 临时 Edge 离线交接，跨站点数据隔离");
    }
    finally { dir.Delete(true); }
    return;
}

if (args is not (["--login"] or ["--check"] or ["--restricted"]))
    throw new Exception("用法 --offline | --browser | --login | --check | --restricted");

using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(9));
var token = stop.Token;
var data = LocalData.Default();
using var channel = new ProcessChannel(ExtractionTools.Default(data).Prepare,TimeSpan.FromSeconds(60));
using var login = new YouTubeLogin(data,channel);
using var account = new YouTubeAccount(login);
try
{
    if (args is ["--login"])
    {
        await account.Login(new Steps(),token);
        Console.WriteLine("PASS 官网确认身份");
    }
    if (!await account.Validate(token)) throw new InvalidOperationException("没有有效登录");
    Console.WriteLine("PASS 独立请求重新验证身份");
    var dir = Directory.CreateTempSubdirectory("shiliu-yt-signed-");
    try
    {
        var local = new LocalData(dir.FullName);
        var workspace = new Workspace(local);
        workspace.Data.MediaToolDirectory = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
            ?? data.Location("tools/8.1.2");
        var budget = new Bandwidth();
        using var transfer = YouTubeTransfer.Create(budget);
        var media = new MediaTools(local,workspace);
        var extractor = new MediaExtractor(channel);
        var site = new YouTubeSite(extractor,transfer,media,account);
        var input = "https://www.youtube.com/watch?v=DTi8wZ1a1TA";
        if (args is ["--restricted"])
        {
            input = await PrivateLink(token);
            if (!site.Matches(input)) throw new InvalidDataException();
            var guest = new YouTubeSite(extractor,transfer,media);
            try
            {
                await guest.Resolve(input,token);
                Console.WriteLine("未证实权限限制，访客可解析");
                Environment.ExitCode = 2;
            }
            catch (ExtractionException e) when (e.Error == ExtractionError.Restricted)
            {
                Console.WriteLine("PASS 访客被明确拒绝");
            }
            catch (ExtractionException e) when (e.Error == ExtractionError.Challenge)
            {
                Console.WriteLine("访客触发人机验证，不能据此判定内容权限");
                Environment.ExitCode = 2;
            }
        }
        var catalog = await site.Resolve(input,token);
        Console.WriteLine("PASS 带身份解析");
        var plan = await Preflight.Check(new Selection(catalog),dir.FullName,new Sites([site],[account]),workspace,token);
        if (plan.Ready.Count != 1) throw new InvalidDataException("公开样本预检失败");
        var output = plan.Ready.Single().Output with { Path = local.Location("test.mp4") };
        await site.Download(output,dir.FullName,false,new Progress<Transfer>(),token);
        if (!await account.Validate(token)) throw new InvalidOperationException("身份失效");
        Console.WriteLine("PASS 带身份样本预检、分轨下载、封装及校验");
    }
    finally { dir.Delete(true); }
}
catch (Exception error)
{
    Console.Error.WriteLine(error is ExtractionException ? error.Message : error.GetType().Name);
    Environment.ExitCode = 1;
}

// 对话框的 stdout 仅通过匿名管道回给本进程。链接不经过命令行、宿主终端或测试日志。
static async Task<string> PrivateLink(CancellationToken token)
{
    const string dialog = """
        Add-Type -AssemblyName System.Windows.Forms
        $form = New-Object Windows.Forms.Form -Property @{Text='拾流 · YouTube 权限实测';Width=530;Height=180;StartPosition='CenterScreen';TopMost=$true}
        $label = New-Object Windows.Forms.Label -Property @{Left=18;Top=16;Width=480;Height=40;Text="请粘贴本人有权保存的受限视频链接。建议选择短片。`n将对比访客与已登录访问，测试成品在验证后删除。"}
        $box = New-Object Windows.Forms.TextBox -Property @{Left=18;Top=60;Width=460;MaxLength=4096;UseSystemPasswordChar=$true}
        $ok = New-Object Windows.Forms.Button -Property @{Text='开始验证';Left=370;Top=97;Width=108;Height=30;DialogResult='OK'}
        $form.Controls.AddRange(@($label,$box,$ok))
        $form.AcceptButton=$ok
        if ($form.ShowDialog() -eq 'OK') { [Console]::Write($box.Text.Trim()) }
        $form.Dispose()
        """;
    using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
        @"WindowsPowerShell\v1.0\powershell.exe"))
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        ArgumentList = { "-NoProfile", "-STA", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(dialog)) }
    })!;
    using var registration = token.Register(() => { if (!process.HasExited) process.Kill(); });
    var result = await process.StandardOutput.ReadToEndAsync(token);
    await process.WaitForExitAsync(token);
    return result;
}

sealed class Steps : IProgress<Transfer>, IProgress<LoginStep>
{
    public void Report(Transfer p) { }
    public void Report(LoginStep p) => Console.WriteLine(p.Message);
}
