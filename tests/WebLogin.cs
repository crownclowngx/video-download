#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VideoDownload;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;

// Windows 原生宿主烟测，独立于网易。通过应用内测试按钮驱动，无账号输入。
static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 0;
        AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();
        var folder = Directory.CreateTempSubdirectory("shiliu-browser-test-");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var result = 1;
        var local = new LocalData(folder.FullName);
        var workspace = new Workspace(new WorkspaceFile(local), new OutputStorage());
        workspace.Data.Directory = Path.Combine(Path.GetPathRoot(folder.FullName)!, "课程资料");
        var auth = new Campus(args.Contains("--official"));
        var sites = new Sites([], [auth]);
        var storage = new TemporaryCleanup(workspace, new TemporaryDirectory());
        var window = new MainWindow(sites, new DownloadQueue(sites,workspace,storage), workspace,
            new MediaTools(local,workspace.Preferences),new InputResolver(sites), new Bandwidth(),storage, new(new ManifestFiles(local)))
            { ShowActivated = false, ShowInTaskbar = false };
        window.Opened += async (_,_) =>
        {
            try
            {
                void Capture(string name)
                {
                    if (Environment.GetEnvironmentVariable("SHILIU_SCREENS") is not { Length: > 0 } folder)
                        return;
                    // Avalonia 只绘制外框和加载提示，原生网页的身份及图像不进入基准图。
                    using var frame = new Avalonia.Media.Imaging.RenderTargetBitmap(
                        new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height));
                    frame.Render(window);
                    frame.Save(Path.Combine(folder, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                }
                async Task Click(string label)
                {
                    await Task.Delay(200);
                    var button = window.GetVisualDescendants().OfType<Button>().First(b =>
                        b.IsEffectivelyVisible && b.IsEffectivelyEnabled && AutomationProperties.GetName(b) == label);
                    if (label == "我已登录，重新检查")
                        auth.Approved = true;
                    button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                }
                await Click("设置");
                await Click("登录");
                await auth.Opened.Task.WaitAsync(stop.Token);
                Capture("web-login-dark");
                await Click("稍后再说");
                await auth.Cancelled.Task.WaitAsync(stop.Token);
                if (auth.Account != null) throw new Exception("取消后更新了账号");
                Console.WriteLine("PASS 校园文献站网页宿主创建与取消");
                await Click("完成");
                await Click("切换主题");
                window.Width = 900;
                window.Height = 640;
                auth.Opened = new();
                await Click("设置");
                await Click("登录");
                await auth.Opened.Task.WaitAsync(stop.Token);
                Capture("web-login-compact");
                await Click("我已登录，重新检查");
                await Task.Delay(500);
                if (auth.Account != "读者") throw new Exception("授权未返回");
                result = 0;
                Console.WriteLine("PASS 窄窗口重新登录与账号复验");
                await Task.Delay(2000);
            }
            catch (Exception e) { Console.WriteLine(e); }
            finally { stop.Cancel(); }
        };
        window.Show();
        Dispatcher.UIThread.MainLoop(stop.Token);
        window.Close();
        folder.Delete(true);
        return result;
    }
}

sealed class Campus(bool official) : IAuthProvider
{
    public string Site => "campus";
    public string Name => "校园文献站";
    public string Method => "网页登录";
    public string? Account { get; private set; }
    public TaskCompletionSource Opened = new(), Cancelled = new();
    public bool Approved;
    public async Task Login(IProgress<LoginStep> steps, CancellationToken token)
    {
        Uri start = !official ? new("https://example.org/") : !Cancelled.Task.IsCompleted
            ? new("https://study.163.com/member/login.htm")
            : new("https://open.163.com/special/login_common?ispc=1&curl=https%3A%2F%2Fopen.163.com%2F");
        var page = new WebLoginPage(start, [start.Host], new(start, "/"));
        if (page.Allows(new("https://example.org.fake/")) || page.Allows(new("http://example.org/")))
            throw new Exception("允许不可信跳转");
        steps.Report(new("请在官网完成登录，验证后自动返回。", Web:page));
        try
        {
            var browser = await page.Opened(token);
            await browser.Session([page.Start], token);
            Console.WriteLine($"PASS {start.Host} 页面加载，私有浏览会话可用");
            Opened.TrySetResult();
            if (!Cancelled.Task.IsCompleted) await Task.Delay(Timeout.Infinite, token);
            do { await browser.WaitForCheck(token); } while (!Approved);
            token.ThrowIfCancellationRequested();
            Account = "读者";
        }
        catch (OperationCanceledException) { Cancelled.TrySetResult(); throw; }
        catch (Exception e) { Opened.TrySetException(e); throw; }
    }
    public Task<bool> Validate(CancellationToken token) => Task.FromResult(Account != null);
    public void Logout() => Account = null;
}
