#:project ../src/VideoDownload/VideoDownload.csproj
#:package Avalonia.Headless@12.1.6
#:property PublishAot=false
using System.Diagnostics;
using System.Net;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using VideoDownload;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Providers.DingTalk;

AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions
{ UseHeadlessDrawing = false }).SetupWithoutStarting();
if (new ServiceCollection().AddDingTalk().Count != 0) throw new Exception("默认配置意外开放钉钉");
Console.WriteLine("PASS 未选择试验入口时不注册钉钉服务");
foreach (bool dark in new[] { true, false })
{
    var dir = Directory.CreateTempSubdirectory("shiliu-ding-window-");
    var data = new LocalData(dir.FullName);
    var workspace = new Workspace(new WorkspaceFile(data), new OutputStorage());
    workspace.Data.Dark = dark;
    workspace.Data.Directory = dir.FullName;
    var media = new MediaTools(data, workspace.Preferences);
    var bandwidth = new Bandwidth();
    using var services = new ServiceCollection()
        .AddSingleton(data).AddSingleton(workspace.Storage).AddSingleton<AppPreferences>(workspace.Preferences)
        .AddSingleton(media).AddSingleton<ITransferBudget>(bandwidth)
        .AddDingTalk(Enum.GetValues<DingKind>()).AddSingleton<Sites>().BuildServiceProvider();
    var installed = services.GetRequiredService<Sites>();
    if (installed.All.Count != 1 || installed.Accounts.Count != 4 ||
        installed.Accounts.Values.Select(a => a.Site).Distinct().Count() != 4) throw new Exception("依赖组装错误");
    Console.WriteLine("PASS 生产组装注册一个站点和四个独立授权范围");
    using var limited = new ServiceCollection()
        .AddSingleton(data).AddSingleton(workspace.Storage).AddSingleton<AppPreferences>(workspace.Preferences)
        .AddSingleton(media).AddSingleton<ITransferBudget>(bandwidth)
        .AddDingTalk(DingKind.Live).AddSingleton<Sites>().BuildServiceProvider();
    var trial = limited.GetRequiredService<Sites>();
    var resolver = new InputResolver(trial);
    if (trial.Accounts.Count != 1 || !trial.Accounts.ContainsKey("dingtalk")
        || resolver.Resolve(resolver.Prepare("dingtalk:meeting/CONF").Single(), default).GetAwaiter().GetResult()
            is not InputFailure { LoginSite: null, Request.Source.Site: "dingtalk" })
        throw new Exception("仅启用直播时其他入口不应尝试登录");
    Console.WriteLine("PASS 只开放直播时会议明确停止，保留原入口");
    var login = new Login();
    var account = new DingTalkAccount(DingKind.Meeting, data, login);
    using var transfer = new DingTalkTransfer(bandwidth, new Sample(), () => 1);
    var site = new DingTalkSite(new DingTalkSource([account]), transfer, media, workspace.Storage);
    var sites = new Sites([site], [account]);
    var storage = new TemporaryCleanup(workspace, new TemporaryDirectory());
    var queue = new DownloadQueue(sites, workspace, storage);
    var window = new MainWindow(sites, queue, workspace, media, new InputResolver(sites),
        bandwidth, storage, new(new ManifestFiles(data)))
    { Width = dark ? 1280 : 900, Height = dark ? 850 : 640 };
    IEnumerable<T> Visible<T>() where T : Control => window.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);
    void Wait(Func<bool> done)
    {
        var clock = Stopwatch.StartNew();
        do
        {
            Dispatcher.UIThread.RunJobs();
            if (done()) return;
            Thread.Sleep(15);
        } while (clock.Elapsed.TotalSeconds < 7);
        throw new Exception("未到达指定页面 " + string.Join(" ", Visible<TextBlock>().Select(t => t.Text)));
    }
    void Expect(string title) => Wait(() => Visible<TextBlock>().Any(x => x.Text?.Contains(title) == true));
    void Click(string name)
    {
        Button? button = null;
        Wait(() => (button = Visible<Button>().FirstOrDefault(b => b.IsEffectivelyEnabled &&
            AutomationProperties.GetName(b) == name)) != null);
        button!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    }
    try
    {
        window.Show();
        const string input = "dingtalk:meeting/CONF/second";
        Visible<TextBox>().First().Text = input;
        Click("解析链接");
        Expect("扫码确认");
        Click("稍后再说");
        Wait(() => login.Cancelled == 1);
        if (Visible<TextBox>().First().Text != input || queue.Jobs.Count != 0)
            throw new Exception("取消时输入或队列变化");
        Console.WriteLine("PASS 扫码取消保留原始会议链接");
        Click("解析链接");
        Expect("扫码确认");
        login.Ready.SetResult(Guid.NewGuid());
        Expect("第二段录像");
        Expect("第一段录像");
        Expect("本次会议");
        if (queue.Jobs.Count != 0 || !Visible<Button>().Any(b => AutomationProperties.GetName(b) == "加入队列"))
            throw new Exception("登录后未回到确认页");
        Console.WriteLine($"PASS {(dark ? "深色 1280×850" : "浅色 900×640")} 授权后恢复原会议两段，等待确认");
        Click("返回");
    }
    finally { window.Close(); dir.Delete(true); }
}

sealed class Login : IDingBrowser
{
    public TaskCompletionSource<Guid> Ready = new();
    public int Cancelled;
    public async Task<Guid> Open(DingLink? target, CancellationToken ct)
    {
        if (target?.Target != "second") throw new Exception("登录丢失目标");
        Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { return await Ready.Task.WaitAsync(ct); }
        catch (OperationCanceledException) { Interlocked.Increment(ref Cancelled); throw; }
    }
    public Task<bool> Verify(Guid profile, DingLink? link, CancellationToken ct) => Task.FromResult(true);
    public Task<DingPage> Read(Guid profile, DingLink link, CancellationToken ct) =>
        Task.FromResult(new DingPage("测试会议", "org", "offline", [
            new("first","a","v1","第一段录像",SaveRight.Denied),
            new("second","b","v1","第二段录像",SaveRight.Granted,new("https://vod.mcs.dingtalk.com/v.m3u8"),10)
        ]));
    public void Forget(Guid profile) { }
}
sealed class Sample : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent("#EXTM3U\n#EXTINF:10,\ns.ts\n#EXT-X-ENDLIST\n") });
}
