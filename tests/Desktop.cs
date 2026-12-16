#:project ../src/VideoDownload/VideoDownload.csproj
#:package Avalonia.Headless@12.1.6
#:property PublishAot=false
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VideoDownload;
using VideoDownload.Core;

AppBuilder
    .Configure<App>()
    .UseSkia()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .SetupWithoutStarting();
var dir = Directory.CreateTempSubdirectory("shiliu-desktop-").FullName;
var local = new LocalData(dir);
var workspace = new Workspace(local);
workspace.Data.Directory = dir;
var auth = new FixtureAuth();
var sites = new Sites([new FixtureSite()], [auth]);
var queue = new DownloadQueue(sites, workspace, new Bandwidth());
var window = new MainWindow(sites, queue, workspace, new MediaTools(local, workspace));
window.Show();
void Spin(int ms = 100)
{
    var watch = System.Diagnostics.Stopwatch.StartNew();
    do
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(5);
    } while (watch.ElapsedMilliseconds < ms);
}
IEnumerable<T> Controls<T>()
    where T : Control =>
    window.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);
void Click(string label)
{
    Spin();
    var button =
        Controls<Button>()
            .FirstOrDefault(b => AutomationProperties.GetName(b) == label && b.IsEffectivelyEnabled)
        ?? throw new Exception("没有可用按钮 " + label);
    button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    Spin();
}
void Expect(string text)
{
    Spin();
    if (!Controls<TextBlock>().Any(t => t.Text?.Contains(text) == true))
        throw new Exception(
            $"未显示 {text}。当前文案 "
                + string.Join(" ", Controls<TextBlock>().Select(t => t.Text))
        );
    Console.WriteLine("PASS " + text);
}
Expect("粘贴链接开始下载");
var input = Controls<TextBox>().First();
input.Focus();
input.Text = "sample";
Spin();
window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
Expect("1 节  ·  3 个文件");
Click("本章");
Expect("3 节  ·  7 个文件");
Click("整门课");
Expect("8 节  ·  17 个文件");
Click("当前节");
Click("切换主题");
window.Width = 900;
window.Height = 640;
Expect("1 节  ·  3 个文件");
Click("存入资源库");
Click("加入队列");
Spin(500);
if (queue.Jobs.Single().Finished == null)
    throw new Exception("队列未完成");
Click("历史记录");
Expect("演示课程");
Click("资源库");
Expect("演示课程");
Click("选择下载内容");
Expect("1 节  ·  3 个文件");
Click("设置");
Expect("全部站点与账号");

// 从已有选择进入账号管理。取消第一次验证，再允许第二次完成，确认只恢复发起位置。
Click("登录");
Expect("等待确认");
Click("稍后再说");
Expect("未登录");
Click("登录");
auth.Confirm();
Expect("演示账号");
Click("完成");
Expect("1 节  ·  3 个文件");
if (queue.Jobs.Count != 1)
    throw new Exception("登录后不应自动提交");
window.Close();
Directory.Delete(dir, true);

/// <summary>
/// 测试只模拟站点确认事件，无需二维码或外部账号。界面仍使用生产环境的登录协调流程。
/// </summary>
sealed class FixtureAuth : IAuthProvider
{
    public string Site => "test";
    public string Method => "站点授权";
    public string? Account { get; private set; }
    private readonly TaskCompletionSource approved = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    public void Confirm() => approved.SetResult();

    public async Task Login(IProgress<LoginStep> steps, CancellationToken ct)
    {
        steps.Report(new LoginStep("等待确认"));
        await approved.Task.WaitAsync(ct);
        Account = "演示账号";
    }

    public Task<bool> Validate(CancellationToken token) => Task.FromResult(Account != null);

    public void Logout() => Account = null;
}

sealed class FixtureSite : ISite
{
    public string Id => "test";
    public string Name => "测试站点";

    public bool Matches(string input) => input == "sample";

    public Task<Catalog> Resolve(string input, CancellationToken ct)
    {
        var root = new Node("root", "演示课程") { Folder = "root" };
        for (int group = 0; group < 2; group++)
        {
            var chapter = new Node("c" + group, "章" + group) { Folder = "chapter" };
            root.Children.Add(chapter);
            for (int i = 0; i < (group == 0 ? 3 : 5); i++)
            {
                var id = chapter.Id + "-" + i;
                var section = new Node(id, "课时 " + i) { Number = (i + 1).ToString("D2") };
                chapter.Children.Add(section);
                foreach (
                    var ext in id == "c0-1" ? new[] { "txt", "pdf", "csv" } : new[] { "txt", "pdf" }
                )
                    section.Children.Add(
                        new Node(id + ext, section.Title)
                        {
                            File = new Resource(Id, id + ext, ext, ext, id, "节"),
                        }
                    );
            }
        }
        return Task.FromResult(
            new Catalog(
                Id,
                root.Title,
                input,
                null,
                root,
                "c0-1",
                ["c0-1"],
                [new("当前节", "c0-1"), new("本章", "c0"), new("整门课", "root")],
                [new("root", "课程目录"), new("chapter", "按章保存")]
            )
        );
    }

    public Task<Availability> Inspect(Resource file, Options options, CancellationToken ct) =>
        Task.FromResult(new Availability());

    public Task Download(
        Output output,
        string work,
        bool restart,
        IProgress<Transfer> progress,
        CancellationToken ct
    ) => File.WriteAllTextAsync(output.Path, "test", ct);
}
