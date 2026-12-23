#:project ../src/VideoDownload/VideoDownload.csproj
#:package Avalonia.Headless@12.1.6
#:property PublishAot=false
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VideoDownload;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;

AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions
    { UseHeadlessDrawing = false }).SetupWithoutStarting();
var folder = Directory.CreateTempSubdirectory("shiliu-campus-");
var local = new LocalData(folder.FullName);
var workspace = new Workspace(new WorkspaceFile(local), new OutputStorage());
var campus = new Campus();
var sites = new Sites([], [campus]);
var storage = new TemporaryCleanup(workspace, new TemporaryDirectory());
var queue = new DownloadQueue(sites, workspace, storage);
var window = new MainWindow(sites, queue, workspace, new MediaTools(local, workspace.Preferences),
    new InputResolver(sites), new Bandwidth(), storage, new(new ManifestFiles(local)));
IEnumerable<T> Visible<T>() where T : Control => window.GetVisualDescendants().OfType<T>()
    .Where(c => c.IsEffectivelyVisible);
void Wait(Func<bool> done)
{
    var elapsed = Stopwatch.StartNew();
    do
    {
        Dispatcher.UIThread.RunJobs();
        if (done()) return;
        Thread.Sleep(15);
    } while (elapsed.Elapsed.TotalSeconds < 6);
    throw new Exception("未进入预期状态 " + string.Join(" ", Visible<TextBlock>().Select(t => t.Text)));
}
void Expect(string message) => Wait(() => Visible<TextBlock>().Any(t => t.Text?.Contains(message) == true));
void Click(string name)
{
    Button? button = null;
    Wait(() => (button = Visible<Button>().FirstOrDefault(b => b.IsEffectivelyEnabled
        && AutomationProperties.GetName(b) == name)) != null);
    button!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
}
try
{
    window.Show();
    Click("设置");
    Click("登录");
    Expect("请在外部浏览器确认");
    var old = campus.Completion;
    Click("稍后再说");
    Expect("未登录");
    old.TrySetResult("已作废");
    Wait(() => campus.Cancelled == 1);
    if (campus.Account != null) throw new Exception("迟到登录结果污染了账号");
    Console.WriteLine("PASS 校园官网等待、取消、丢弃迟到响应");
    Click("登录");
    Expect("请在外部浏览器确认");
    campus.Completion.SetException(new TimeoutException("校园登录超时"));
    Expect("校园登录超时");
    Click("重试");
    Expect("请在外部浏览器确认");
    campus.Completion.SetResult("校园读者");
    Expect("校园读者");
    if (campus.Attempts != 3 || queue.Jobs.Count != 0) throw new Exception("额外会话或下载");
    Console.WriteLine("PASS 超时、新会话重试与设置原位恢复，无额外下载");
}
finally { window.Close(); folder.Delete(true); }

sealed class Campus : IAuthProvider
{
    public string Site => "campus";
    public string Name => "校园文献";
    public string Method => "外部浏览器";
    public string? Account { get; private set; }
    public int Attempts, Cancelled;
    public TaskCompletionSource<string> Completion = new();
    public async Task Login(IProgress<LoginStep> steps, CancellationToken token)
    {
        Attempts++;
        Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        steps.Report(new("请在外部浏览器确认"));
        try
        {
            var identity = await Completion.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            Account = identity;
        }
        catch (OperationCanceledException) { Cancelled++; throw; }
    }
    public Task<bool> Validate(CancellationToken token) => Task.FromResult(Account != null);
    public void Logout() => Account = null;
}
