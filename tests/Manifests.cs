#:project ../src/VideoDownload/VideoDownload.csproj
#:package Avalonia.Headless@12.1.6
#:property PublishAot=false
using System.Text;
using System.Text.Json;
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
using VideoDownload.Manifests;

static void Check(bool success, string label)
{
    if (!success) throw new Exception(label);
    Console.WriteLine("PASS " + label);
}
static void Reject(Action action, string label)
{
    try { action(); }
    catch (Exception ex) when (ManifestLibrary.FileProblem(ex)) { Check(true, label); return; }
    throw new Exception(label);
}

var dir = Directory.CreateTempSubdirectory("shiliu-local-");
try
{
    var local = new LocalData(dir.FullName);
    var file = local.Location("fluids.json");
    File.Copy("docs/subscriptions/fluids.json", file);
    var files = new ManifestFiles(local);
    var library = new ManifestLibrary(files);
    var original = library.Open(file);
    var sample = File.ReadAllText(file);
    var doc = original.Document;
    var nodes = doc.Outline().Select(p => p.Node).ToArray();
    Check(nodes.Length == 7 && nodes[5].Matches("控制体") && nodes[5].Address(true)!.EndsWith("p=3")
        && nodes[1].Address(true) == nodes[1].Url && nodes[6].Address(true) == null, "目录、标签、双地址、单地址和排期");
    foreach (var bad in new[] {
        sample.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2"),
        sample.Replace("\"vectors\"", "\"mass\""), sample.Replace("\"items\"", "\"bad\""),
        sample.Replace("\"title\": \"质量守恒\"", "\"title\": \"一\", \"title\": \"二\""),
        sample.Replace("2027-01-08", "2027-02-30"), sample.Replace("https://example.org", "file:///C:/Users")
    }) Reject(() => ManifestFormat.Parse(Encoding.UTF8.GetBytes(bad)), "拒绝损坏清单");
    Reject(() => ManifestFormat.Parse(new byte[ManifestFormat.MaxBytes + 1]), "限制文件大小");
    var large = Manifest.Create();
    for (int i = 0; i < ManifestFormat.MaxNodes; ++i)
        large.Items.Add(new() { Id = $"book-{i}", Type = "source", Title = $"文献 {i}",
            Url = $"https://example.org/books/{i}" });
    var books = local.Location("books.json");
    File.WriteAllBytes(books, ManifestFormat.Export(large));
    var booksEntry = library.Open(books);
    Check(booksEntry.Document.Items.Count == ManifestFormat.MaxNodes, "大清单导出并从磁盘加载到节点上限");
    library.Remove(booksEntry);
    large.Items.Add(new() { Id = "extra", Type = "group", Title = "附录", Children = [] });
    Reject(() => ManifestFormat.Export(large), "超过节点上限仍拒绝导出");
    var unknown = ManifestFormat.Parse(Encoding.UTF8.GetBytes(sample.Replace("\"scheduled\"", "\"future\"")));
    Check(!unknown.CanEdit && !unknown.Items.Last().Children!.Last().Known, "未知节点只读");
    Reject(() => ManifestFormat.Export(unknown), "禁止丢失未知数据");
    foreach (var unsafeUrl in new[] { "https://example.org/a?token=x", "https://a:b@example.org/",
        "https://localhost/", "https://example.org/video.m3u8", "data:text/html,hi", "https://example.org/?%73ig=xyz" })
        Check(!ManifestFormat.ValidUrl(unsafeUrl), "拒绝凭据、本地或临时流地址");
    var draft = library.Create(original);
    var edit = new ManifestEditor(draft);
    edit.Select("basics");
    edit.Duplicate();
    Check(edit.Document.Outline().Select(p => p.Node.Id).Distinct().Count() == 11, "整章复制生成独立编号");
    edit.Undo();
    edit.Undo(true);
    edit.Remove();
    edit.Select("mass");
    edit.Move("basics");
    edit.Reorder(-1);
    Check(edit.Current?.Parent?.Id == "basics" && edit.Current.Siblings[2].Id == "mass", "跨章移动和排序");
    edit.Select("derivation");
    var scheduled = edit.Current!.Node;
    edit.Change(() => { scheduled.Type = "source"; scheduled.Date = null; });
    library.Save(draft);
    Reject(() => library.Export(draft, local.Location("bad.json"), null), "未完成草稿不能导出");
    var restart = new ManifestLibrary(files);
    restart.Load();
    draft = restart.Entries.Single(e => e.IsDraft);
    edit = new(draft);
    Check(edit.Current?.Node.Id == "derivation" && edit.Current.Node.Url == null, "重启后恢复焦点与未完成草稿");
    edit.Current!.Node.Url = "https://example.org/lesson";
    edit.Current.Node.MainlandUrl = "bad";
    Check(ManifestFormat.Issues(draft.Document).Single().Field == "大陆链接", "大陆链接错误不回退");
    edit.Current.Node.MainlandUrl = "   ";
    Check(edit.Current.Node.Address(true) == edit.Current.Node.Url, "空白按未填写处理");
    edit.Current.Node.MainlandUrl = null;
    var second = local.Location("second.json");
    restart.Export(draft, second, null);
    var other = new ManifestLibrary(new ManifestFiles(new LocalData(local.Location("device2"))));
    var opened = other.Open(second);
    var another = other.Create(opened);
    var third = local.Location("third.json");
    other.Export(another, third, null);
    Check(File.ReadAllText(file) == sample && File.ReadAllText(third) == File.ReadAllText(second) &&
        !File.ReadAllText(third).Contains("focus") && !File.ReadAllText(third).Contains(dir.FullName),
        "独立数据目录打开、编辑和导出，原件不变且不混入草稿状态");
    File.WriteAllText(second, "external");
    File.WriteAllText(file, sample + " ");
    Reject(() => restart.Export(draft, file, restart.ExistingHash(file)), "另存后仍保护外部修改的原文件");
    Reject(() => restart.Export(draft, second, restart.ExistingHash(second)), "检测外部修改");
    Reject(() => files.Write(second, [1], draft.LastHash), "写入前复核目标内容");
    other.Refresh(opened);
    Check(opened.Error != null && opened.Document.Items.Count == 2 && File.ReadAllText(second) == "external", "无效更新保留上次有效版本");
    other.Load();
    Check(other.Entries.Single().Error != null, "重启仍可读取缓存");
    var moved = other.Open(third, other.Entries.Single());
    other.Remove(moved);
    Check(File.Exists(third) && other.Entries.Count == 0, "重新定位和移除不删文件");
    var backup = local.Location("backup.draft.json");
    restart.Backup(draft, backup);
    Check(other.Open(backup) is { IsDraft: true, Focus: "derivation" }, "独立恢复草稿");
    var deep = new ManifestEditor(library.Create());
    for (var i = 0; i < ManifestFormat.MaxDepth; i++) deep.Add("group");
    Reject(() => deep.Add("source"), "过深插入回滚");
    Check(deep.Document.Outline().Count() == ManifestFormat.MaxDepth, "回滚保留完整目录");

    AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions
        { UseHeadlessDrawing = false }).SetupWithoutStarting();
    var ui = new LocalData(local.Location("desktop"));
    var shelf = new ManifestLibrary(new ManifestFiles(ui));
    shelf.Open(file);
    var workspace = new Workspace(new WorkspaceFile(ui), new OutputStorage());
    var temp = new TemporaryCleanup(workspace, new TemporaryDirectory());
    var sites = new Sites([], []);
    var queue = new DownloadQueue(sites, workspace, temp);
    var window = new MainWindow(sites, queue, workspace, new MediaTools(ui, workspace.Preferences),
        new InputResolver(sites), new Bandwidth(), temp, shelf);
    window.Show();
    void Spin(int ms = 65)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        do { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); } while (watch.ElapsedMilliseconds < ms);
    }
    IEnumerable<T> Visible<T>() where T : Control => window.GetVisualDescendants().OfType<T>()
        .Where(c => c.IsEffectivelyVisible && c.IsEffectivelyEnabled);
    void Click(string name)
    {
        Spin();
        var button = Visible<Button>().LastOrDefault(c => AutomationProperties.GetName(c) == name)
            ?? throw new Exception("缺少按钮 " + name + " " + string.Join(" ", Visible<Button>().Select(AutomationProperties.GetName)));
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Spin();
    }
    TextBox Field(string name) => Visible<TextBox>().Single(c => AutomationProperties.GetName(c) == name);
    void Screen(string name)
    {
        Spin(220);
        if (Environment.GetEnvironmentVariable("SHILIU_SCREENS") is not { Length: > 0 } output) return;
        using var frame = window.CaptureRenderedFrame() ?? throw new Exception("渲染失败");
        frame.Save(Path.Combine(output, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }
    Click("资源库");
    Click("阅读");
    Visible<TextBox>().Single().Text = "控制体";
    Spin();
    Check(Visible<SelectableTextBlock>().Count() == 1, "按导读和标签筛选");
    Visible<TextBox>().Single().Text = "";
    Spin();
    Click("大陆优先");
    Check(Visible<SelectableTextBlock>().Any(t => t.Text!.EndsWith("p=3")), "实际阅读视图切换大陆入口");
    Click("编辑副本");
    Click("质量守恒");
    Screen("manifest-editor");
    Click("切换主题");
    Screen("manifest-editor-light");
    Click("切换主题");
    Field("标题").Text = "质量守恒定律";
    Click("撤销");
    Check(Field("标题").Text == "质量守恒", "表单撤销");
    Click("重做");
    Click("预览与导出");
    Screen("manifest-preview");
    Click("返回编辑");
    window.Width = 900;
    window.Height = 640;
    Spin();
    Screen("manifest-compact-dark");
    Click("切换主题");
    Screen("manifest-compact");
    Check(Field("标题").Text == "质量守恒定律", "主题和紧凑窗口保留编辑内容");
    Click("大纲");
    Click("添加内容");
    Click("资源入口");
    Click("预览与导出");
    Click("查看问题 1");
    Click("定位");
    Field("原版链接").Text = "https://example.org/new";
    Click("预览与导出");
    Click("大陆优先");
    Screen("manifest-reader-compact");
    Click("返回编辑");
    Click("大纲");
    Click("批量粘贴");
    Visible<TextBox>().Single().Text = "bad\nhttps://example.org/new\nhttps://example.org/test";
    Click("核对链接");
    Click("确认添加");
    Click("历史记录");
    Click("资源库");
    Click("继续编辑");
    Check(shelf.Entries.First().Document.Outline().Count() == 10 && queue.Jobs.Count == 0, "批量粘贴跳过坏行、保留重复、导航恢复且无任务");
    Click("大纲");
    Click("资源库");
    Click("新建清单");
    Click("添加章节");
    var pending = shelf.Entries.First();
    var blocked = Directory.CreateDirectory(Path.Combine(ui.Location("manifests"), $"{pending.Key:N}.json.new"));
    Field("标题").Text = "测试章节";
    using (var stop = new CancellationTokenSource(900))
        Dispatcher.UIThread.MainLoop(stop.Token);
    Check(pending.Error != null, "自动保存失败时持续提示");
    Click("历史记录");
    Click("关闭");
    Check(Field("标题").Text == "测试章节", "保存失败时取消离开并保留修改");
    blocked.Delete();
    Click("保存草稿");
    Check(pending.Error == null, "恢复保存后清除提示");
    window.Close();
    Spin();
    shelf.Load();
    Check(shelf.Entries.Any(e => e.Document.Items.Any(n => n.Title == "测试章节")), "新建草稿与保存");
}
finally { dir.Delete(true); }
