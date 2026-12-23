#:project ../src/VideoDownload/VideoDownload.csproj
#:package Avalonia.Headless@12.1.6
#:property PublishAot=false
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VideoDownload;
using VideoDownload.Core;
using VideoDownload.Infrastructure;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Manifests;
using VideoDownload.Providers.Slmath;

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
    var linked = ManifestFormat.Parse(ManifestFormat.Export(doc));
    var chapter = linked.Items[0];
    Check(!Encoding.UTF8.GetString(ManifestFormat.Export(linked)).Contains("canEdit"), "清单不导出编辑能力");
    Check(!chapter.BilibiliPublished, "已有大陆链接不推断发布状态");
    chapter.BilibiliPublished = true;
    Check(ManifestFormat.Parse(ManifestFormat.Export(linked)).Items[0].BilibiliPublished &&
        new ManifestMerge(doc, doc, linked).Updated == 1, "发布状态导出、重读与版本差异");
    chapter.BilibiliPublished = false;
    var page = chapter.Children!.Single(n => n.Type == "link");
    Check(chapter.Address(false) == "https://example.org/fluids/basics" &&
        chapter.Address(true) == "https://www.bilibili.com/video/BV1xx411c7mD" &&
        page.Address(true)!.EndsWith("?p=2") && page.Address(false)!.EndsWith("/notes"),
        "章节和参考网页双链接导出重读，保留分 P 参数");
    chapter.Url = null;
    Check(ManifestFormat.Parse(ManifestFormat.Export(linked)).Items[0].Address(false) == chapter.MainlandUrl,
        "章节可只填大陆链接");
    chapter.Url = "file:///test";
    page.MainlandUrl = "https://example.org/?token=test";
    Check(ManifestFormat.Issues(linked).Select(p => p.Field).SequenceEqual(["原版链接","大陆链接"]),
        "章节和参考网页都拒绝私有或敏感地址");
    Reject(() => ManifestFormat.Parse(Encoding.UTF8.GetBytes(sample.Replace("\"date\":",
        "\"mainlandUrl\":\"https://example.org\",\"date\":"))), "排期不能设置大陆链接");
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
    var draft = library.Edit(original);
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
    draft = restart.Entries.Single(e => e.Key == original.Key).Working!;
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
    var another = other.Edit(opened);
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
    var gitSource = local.Location("external.json");
    var external = """
        {
          "schemaVersion": 1,
          "id": "sample",
          "title": "🔹示例",
          "items": [
            {
              "id": "a",
              "type": "group",
              "title": "A",
              "children": []
            }
          ]
        }
        """.ReplaceLineEndings("\n") + "\n";
    File.WriteAllText(gitSource, external);
    var gitRow = library.Open(gitSource);
    var gitDraft = library.Edit(gitRow);
    new ManifestEditor(gitDraft).Change(() => gitDraft.Document.Items[0].BilibiliPublished = true);
    library.SaveOriginal(gitDraft);
    Check(File.ReadAllText(gitSource).Contains("\"bilibiliPublished\": true"), "允许发布后补填地址");
    library.Restore(gitRow);
    Check(File.ReadAllText(gitSource) == external, "保留仓库 JSON 字段次序、换行和特殊字符");
    var deep = new ManifestEditor(library.Create());
    for (var i = 0; i < ManifestFormat.MaxDepth; i++) deep.Add("group");
    Reject(() => deep.Add("source"), "过深插入回滚");
    Check(deep.Document.Outline().Count() == ManifestFormat.MaxDepth, "回滚保留完整目录");

    AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions
        { UseHeadlessDrawing = false }).SetupWithoutStarting();
    var ui = new LocalData(local.Location("desktop"));
    var shelf = new ManifestLibrary(new ManifestFiles(ui));
    var topicPath = ui.Location("slmath.json");
    File.WriteAllBytes(topicPath, ManifestFormat.Export(new Manifest
    {
        SchemaVersion = 1, Id = "slmath-2026", Title = "SLMath",
        Items = [new ManifestNode { Id = "topic-1", Type = "group", Title = "几何测度论 / Geometric Measure Theory",
            Url = "https://www.slmath.org/summer-schools/1154", Tags = ["几何测度论", "Geometric measure theory"],
            DescriptionText = "2026-06-08 至 2026-06-18  ·  1 段录像 / 1 recording  ·  Camillo De Lellis\n\n" +
                "几何测度论研究几何变分问题以及集合和测度的精细结构。课程从欧氏空间中的集合与测度出发，介绍流形链与正则性理论。\n" +
                "先修要求｜实分析与测度论基础。\n\nGeometric measure theory studies geometric variational problems and the fine structure of sets and measures. The course begins with sets and measures in Euclidean space.\nPrerequisites · Real analysis and measure theory.",
            Children = [new ManifestNode { Id = "videos", Type = "group", Title = "视频 / Videos",
                Children = [new ManifestNode { Id = "video-1", Type = "source", Title = "第一讲",
                    Url = "https://player.vimeo.com/video/1234", DescriptionText = "讲者与时长" }] },
                new ManifestNode { Id = "files", Type = "group", Title = "文件资源 / Files", Children = [] }] }]
    }));
    var slmath = shelf.Open(topicPath);
    var workspace = new Workspace(new WorkspaceFile(ui), new OutputStorage());
    var temp = new TemporaryCleanup(workspace, new TemporaryDirectory());
    var sites = new Sites([new Books()], []);
    var resolver = new InputResolver(sites);
    var downloads = new ManifestDownloads(shelf, sites, resolver, [new SlmathOverview()]);
    sites.All.Add(downloads.Id, downloads);
    var queue = new DownloadQueue(sites, workspace, temp);
    var demo = new DemoPublication();
    var subscriptions = new Subscriptions(demo, new PublicationStore(ui), shelf, demo);
    var recommendations = new RecommendedCourses(demo, new PublicationStore(ui), subscriptions);
    var window = new MainWindow(sites, queue, workspace, new MediaTools(ui, workspace.Preferences),
        resolver, new Bandwidth(), temp, shelf, recommendations: recommendations, subscriptions: subscriptions);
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
        // 基准图使用固定示例目录，避免带入当前用户的临时路径。
        foreach (var label in Visible<TextBlock>().Where(t => t.Text?.Contains(dir.FullName) == true))
            label.Text = label.Text!.Replace(dir.FullName, @"D:\课程分类");
        foreach (var label in window.GetVisualDescendants().OfType<TextBlock>())
            if (label.Text?.Contains(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) == true)
                label.Text = @"D:\学习";
            else if (label.Text?.StartsWith("可用 ") == true && label.Text.EndsWith("GB"))
                label.Text = "可用 186.4 GB";
        Spin();
        using var frame = window.CaptureRenderedFrame() ?? throw new Exception("渲染失败");
        frame.Save(Path.Combine(output, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }
    Click("资源库");
    Click("阅读");
    var title = slmath.Document.Items.Single().Title;
    Click("展开全文 " + title);
    Check(Visible<TextBlock>().Any(t => t.MaxLines == 0 && t.Text?.Contains("Prerequisites") == true)
        && !Visible<TextBlock>().Any(t => t.Text == "视频 / Videos"), "说明展开不改变章节状态");
    Click("收起全文 " + title);
    Check(Visible<TextBlock>().Any(t => t.MaxLines == 3 && t.Text?.Contains("Prerequisites") == true),
        "长说明恢复三行预览");
    Visible<TextBox>().Single().Text = "Prerequisites";
    Spin();
    Check(Visible<TextBlock>().Any(t => t.Text == title), "搜索折叠说明末尾的英文");
    Visible<TextBox>().Single().Text = "";
    Spin();
    Click("展开全文 " + title);
    Click("展开 " + title);
    Screen("manifest-description");
    Click("切换主题");
    Screen("manifest-description-light");
    Click("切换主题");
    Click("下载列表 " + title);
    Click("综合");
    Click("预览 综合 综合");
    Check(Visible<TextBlock>().Any(t => t.Text?.Contains("讲者与时长") == true) && queue.Jobs.Count == 0,
        "SLMath 可单选并预览综合文档，无需解析视频");
    Click("关闭");
    Click("返回清单");
    Click("编辑");
    window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, null);
    window.KeyRelease(Key.F, RawInputModifiers.Control, PhysicalKey.F, null);
    Spin();
    var finder = Field("查找目录名称");
    Check(finder.IsFocused, "Ctrl+F 聚焦编辑目录");
    finder.Text = "iDeO";
    Spin();
    window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
    window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
    Spin();
    Check(Field("标题").Text == "视频 / Videos", "忽略英文大小写，回车定位到折叠章节");
    Click("资源库");
    shelf.Remove(shelf.Entries.Single(e => e.Key == slmath.Key));

    // 短目录行离开视口时，带「展开全文」的长行陆续进入，逐格滚动不能被重新布局抵消。
    var reading = Manifest.Create();
    for (int i = 0; i < 20; i++)
        reading.Items.Add(new ManifestNode
        {
            Id = $"chapter-{i}", Type = "group", Title = $"章节 {i}", Children = [],
            DescriptionText = i is >= 4 and < 15 ? "日期\n摘要\n主题\n参考资料" : "简述"
        });
    var readingPath = ui.Location("scroll.json");
    File.WriteAllBytes(readingPath, ManifestFormat.Export(reading));
    var readingEntry = shelf.Open(readingPath);
    Click("资源库");
    Click("阅读");
    var list = Visible<VirtualizingStackPanel>().Single();
    var viewer = list.GetVisualAncestors().OfType<ScrollViewer>().First();
    var point = viewer.TranslatePoint(new Rect(viewer.Bounds.Size).Center, window)!.Value;
    Check(Visible<Button>().Any(b => AutomationProperties.GetName(b) == "展开全文 章节 4") &&
        !Visible<Button>().Any(b => AutomationProperties.GetName(b) == "展开全文 章节 0"), "只有长说明显示全文按钮");
    for (int i = 0; i < 60 && viewer.Offset.Y < viewer.ScrollBarMaximum.Y; i++)
    {
        var before = viewer.Offset.Y;
        window.MouseWheel(point, new Vector(0, -1), Avalonia.Input.RawInputModifiers.None);
        Spin(15);
        if (viewer.Offset.Y <= before) throw new Exception($"阅读页向下滚动发生回退 {before} → {viewer.Offset.Y}");
    }
    Check(viewer.Offset.Y == viewer.ScrollBarMaximum.Y && Visible<TextBlock>().Any(t => t.Text == "章节 19"),
        "混合行高的清单可逐格滚动到末尾");
    shelf.Remove(readingEntry);
    shelf.Open(file);
    Click("资源库");
    Click("阅读");
    Check(!Visible<SelectableTextBlock>().Any(), "首次阅读只显示顶层目录");
    Screen("manifest-reader");
    Click("编辑发布信息 数学基础");
    Field("大陆链接").Text = "bad";
    Click("保存");
    Check(Field("大陆链接").Text == "bad", "无效地址仍可继续修正");
    Field("大陆链接").Text = "https://www.bilibili.com/video/BV1xx411c7mD?p=4";
    Spin();
    Check(Visible<CheckBox>().Single().IsChecked == true && !Visible<TextBlock>().Any(t => t.Text == "请填写有效的公开网页链接。"), "填入 B 站链接时标记发布");
    Screen("manifest-publication");
    Click("保存");
    Check(ManifestFormat.Parse(File.ReadAllBytes(file)).Items[0].BilibiliPublished, "快捷修改写回打开的原路径");
    var filter = Visible<ComboBox>().Single();
    filter.SelectedIndex = 1;
    Spin();
    Check(!Visible<Button>().Any(b => AutomationProperties.GetName(b) == "编辑发布信息 连续介质与守恒律"), "仅显示已发布章节");
    filter.SelectedIndex = 2;
    Spin();
    Check(!Visible<Button>().Any(b => AutomationProperties.GetName(b) == "编辑发布信息 数学基础"), "仅显示未发布章节");
    filter.SelectedIndex = 0;
    Spin();
    Visible<TextBox>().Single().Text = "控制体";
    Spin();
    Check(Visible<SelectableTextBlock>().Count() == 1, "按导读和标签筛选");
    Visible<TextBox>().Single().Text = "";
    Spin();
    Check(!Visible<SelectableTextBlock>().Any(), "清空搜索恢复折叠");
    Click("展开 数学基础");
    Check(Visible<Button>().Any(b => AutomationProperties.GetName(b) == "从大陆链接下载 数学基础") &&
        Visible<Button>().Any(b => AutomationProperties.GetName(b) == "从大陆链接下载 课前自测与阅读材料"),
        "章节和参考网页各自提供站点下载操作");
    Screen("manifest-course-links");
    Click("收起 数学基础");
    Click("展开 连续介质与守恒律");
    Click("收起 连续介质与守恒律");
    Click("展开 连续介质与守恒律");
    Click("大陆优先");
    Check(Visible<SelectableTextBlock>().Any(t => t.Text!.EndsWith("p=3")), "实际阅读视图切换大陆入口");
    Click("下载列表 连续介质与守恒律");
    Check(Visible<TextBlock>().Any(t => t.Text == "质量守恒.pdf") && queue.Jobs.Count == 0,
        "列表进入选择页，不自动提交");
    Click("返回清单");
    Check(Visible<SelectableTextBlock>().Any(t => t.Text!.EndsWith("p=3")), "返回保留目录展开与来源");
    Click("下载 质量守恒");
    Click("取消");
    Click("切换主题");
    Screen("manifest-reader-light");
    Click("切换主题");
    Click("编辑");
    Check(!Visible<Button>().Any(b => AutomationProperties.GetName(b) == "质量守恒"), "编辑目录默认收起");
    Click("展开 数学基础");
    Click("数学基础");
    Check(Field("原版链接").Text == nodes[0].Url && Field("大陆链接").Text!.EndsWith("p=4"), "章节编辑显示两条链接");
    Field("大陆链接").Text = "https://www.bilibili.com/video/BV1xx411c7mD?p=2";
    Click("撤销");
    Check(Field("大陆链接").Text!.EndsWith("p=4"), "撤销章节大陆链接修改");
    var flag = Visible<CheckBox>().Single();
    flag.IsChecked = false;
    flag.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    Spin();
    Check(Field("大陆链接").Text!.EndsWith("p=4"), "取消已发布保留链接");
    Click("撤销");
    Check(Visible<CheckBox>().Single().IsChecked == true, "发布状态可以撤销");
    Screen("manifest-chapter");
    Click("课前自测与阅读材料");
    Check(Field("网页链接").Text == nodes[3].Url && Field("大陆链接").Text == nodes[3].MainlandUrl,
        "参考网页可编辑大陆链接");
    Click("切换主题");
    Screen("manifest-link");
    Click("切换主题");
    Click("全部收起");
    Field("查找目录名称").Text = "不存在的标题";
    Spin();
    Check(Visible<TextBlock>().Any(t => t.Text == "没有匹配的名称"), "无匹配提示");
    Field("查找目录名称").Text = "守恒";
    Spin();
    Click("下一个匹配");
    Check(Field("标题").Text == "连续介质与守恒律", "名称包含查找自动展开");
    Click("下一个匹配");
    Check(Field("标题").Text == "质量守恒", "下一项定位子节点");
    Click("上一个匹配");
    Check(Field("标题").Text == "连续介质与守恒律", "上一项定位父节点");
    Click("质量守恒");
    Screen("manifest-search");
    Click("清空查找");
    Check(Visible<Button>().Any(b => AutomationProperties.GetName(b) == "质量守恒"), "清空查找保留选中路径");
    Screen("manifest-editor");
    Click("切换主题");
    Screen("manifest-editor-light");
    Click("切换主题");
    Field("标题").Text = "质量守恒定律";
    Click("撤销");
    Check(Field("标题").Text == "质量守恒", "表单撤销");
    Click("重做");
    Click("预览与保存");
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
    Field("查找目录名称").Text = "守恒定";
    Spin();
    Click("下一个匹配");
    Check(Field("标题").Text == "质量守恒定律", "紧凑窗口查找直达表单");
    Click("大纲");
    Click("添加内容");
    Click("资源入口");
    Click("预览与保存");
    Click("查看问题 1");
    Click("定位");
    Field("原版链接").Text = "https://example.org/new";
    Click("预览与保存");
    Click("大陆优先");
    Click("展开 数学基础");
    Check(!Visible<Button>().Any(b => AutomationProperties.GetName(b)?.StartsWith("下载列表 ") == true), "草稿预览不启动下载");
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
    Check(shelf.Entries.Single().Working!.Document.Outline().Count() == 10 && queue.Jobs.Count == 0, "批量粘贴后恢复同一行编辑且无任务");
    Click("保存");
    Check(shelf.Entries.Single().Working == null && ManifestFormat.Parse(File.ReadAllBytes(file)).Outline().Count() == 10, "原文件保存未创建新行");
    Click("资源库");
    Check(demo.Checks == 0 && demo.Downloads == 0, "启动和浏览资源库不查询推荐");
    Click("推荐课程库");
    Screen("courses-compact");
    Check(demo.Checks == 1 && demo.Downloads == 0, "首次进入只检查目录");
    Click("下载清单");
    Check(shelf.Entries.Count == 2 && queue.Jobs.Count == 0 && demo.Downloads == 1 &&
        subscriptions.Find(demo.Key)!.Installed is { Recommended: true, Options.Startup: false },
        "只安装选中清单一次，不下载课程，默认不在启动时联网");
    window.Width = 1280;
    window.Height = 850;
    Click("切换主题");
    demo.Number++;
    Click("检查更新");
    Screen("courses-list");
    Click("版本历史");
    Screen("courses-history");
    Click("关闭");
    Click("全部更新（1）");
    Check(subscriptions.Find(demo.Key)!.Document.Revision == "2", "批量更新按已安装版本核对");
    Click("打开");
    Check(Visible<TextBlock>().Any(t => t.Text == "推荐清单 · 只读") &&
        !Visible<Button>().Any(b => AutomationProperties.GetName(b) == "编辑"), "推荐清单只读");
    var managed = subscriptions.Find(demo.Key)!;
    Reject(() => shelf.Edit(managed), "应用管理的推荐副本不能直接编辑");
    Screen("manifest-recommended");
    Click("推荐课程库");
    subscriptions.Configure(managed, null);
    shelf.Remove(managed);
    var gitPath = ui.Location("git-books.json");
    File.Copy(managed.Source!, gitPath);
    var gitEntry = shelf.Open(gitPath);
    Click("检查更新");
    Click("下载清单");
    Visible<ComboBox>().Single().SelectedIndex = 1;
    Click("继续");
    Check(subscriptions.Find(demo.Key) == gitEntry, "推荐来源沿用明确关联的本地路径");
    Click("打开");
    Check(!Visible<Button>().Any(b => AutomationProperties.GetName(b) == "编辑"), "关联文件从推荐入口只读");
    Click("推荐课程库");
    Click("资源库");
    Click("打开本地文件");
    Click("编辑");
    Click("清单信息");
    Field("标题").Text = "本地书单";
    Click("保存");
    Check(ManifestFormat.Parse(File.ReadAllBytes(gitPath)).Title == "本地书单", "关联文件从本地入口直接保存");
    Click("资源库");
    Click("推荐课程库");
    demo.Number++;
    Click("检查更新");
    Click("查看差异");
    Click("取消");
    Check(ManifestFormat.Parse(File.ReadAllBytes(gitPath)).Title == "本地书单", "取消覆盖保留本地改动");
    Click("查看差异");
    Click("确认覆盖");
    Check(ManifestFormat.Parse(File.ReadAllBytes(gitPath)) is { Title: "数学经典著作选读", Revision: "3" } &&
        subscriptions.Find(demo.Key)!.Source == gitPath, "推荐更新覆盖原路径，不合并本地编辑");
    Click("资源库");
    Click("添加订阅");
    Field("课程源地址").Text = "invalid";
    Click("解析并预览");
    Click("关闭");
    Field("课程源地址").Text = "https://courses.example.org/books.json";
    Screen("subscription-add");
    Click("解析并预览");
    Screen("subscription-preview");
    Check(subscriptions.Entries.Count() == 1, "预览不保存");
    Click("确认订阅");
    Check(subscriptions.Entries.Count() == 2 && queue.Jobs.Count == 0, "不同作者可各自发布相同编号");
    demo.Number++;
    Click("检查更新");
    Screen("subscriptions");
    Click("管理订阅");
    Screen("subscription-settings");
    Click("关闭");
    window.Width = 900;
    window.Height = 640;
    Click("切换主题");
    Screen("subscriptions-compact");
    Click("管理订阅");
    Click("取消订阅");
    Click("取消订阅");
    Check(subscriptions.Entries.Count() == 1 && shelf.Entries.Count == 3, "退订转为本地文件");
    Click("添加订阅");
    Field("课程源地址").Text = demo.Key;
    Click("解析并预览");
    Visible<ComboBox>().Single().SelectedIndex = 1;
    Click("确认订阅");
    Check(subscriptions.Find(demo.Key)?.Source == gitPath && shelf.Entries.Count == 3, "重新关联保留原行和本地编辑");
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

sealed class Books : ISite, IManifestFileSource
{
    public string Id => "books";
    public string Name => "书库";
    public bool Matches(string input) => input.StartsWith("https://www.bilibili.com/") || input.StartsWith("https://www.youtube.com/");
    public Resource DescribeFile(string input) => new(Id, input, "文档", "pdf", input, "篇", "doc");
    public Task<Catalog> Resolve(string input, CancellationToken token) => throw new NotSupportedException();
    public Task<Availability> Inspect(Resource file, Options options, CancellationToken token) => Task.FromResult(new Availability());
    public Task Download(Output output, string work, bool allowRestart, IProgress<Transfer> progress,
        CancellationToken token) => throw new NotSupportedException();
}

sealed class DemoPublication(string address = "https://github.com/example/books/blob/main/books.json") : IPublicationSource, ISubscriptionResolver, IRecommendationDirectory
{
    public int Number = 1, Checks, Downloads;
    public string Key => address;
    IPublicationSource IRecommendationDirectory.Open(string url) => Open(url);
    string IRecommendationDirectory.Key => "https://example.org/directory";
    public bool HasHistory => address.Contains("github.com");
    public IPublicationSource Open(string url, string? digest = null) =>
        !url.StartsWith("https://") ? throw new InvalidDataException("请输入公开链接。") :
        url == Key ? this : new DemoPublication(url);
    private static byte[] Data(int n) => ManifestFormat.Export(new Manifest
    {
        SchemaVersion = 1, Id = "books", Title = "数学经典著作选读", Author = "开放学习小组", Revision = n.ToString(),
        Items = [new ManifestNode { Type = "link", Title = "课程目录", Id = "contents", Url = "https://example.org/books" }]
    });
    private static Edition Version(int n) => new($"abcd000{n}", n.ToString(), Data(n).Length, $"2026-12-0{n}", "更新阅读目录");
    public Task<PublicationIndex> Check(PublicationIndex? cached, CancellationToken ct)
    {
        Checks++;
        return Task.FromResult(new PublicationIndex(Number.ToString(), null, DateTimeOffset.Parse("2026-12-21T09:30:00+08:00"),
            [new Recommendation("books", "数学经典著作选读", "开放学习小组", "按年代编排  ·  文献与导读", Version(Number), Key)]));
    }
    public Task<Edition[]> History(string id, Edition current, CancellationToken ct) =>
        Task.FromResult(Enumerable.Range(1, Number).Reverse().Select(Version).ToArray());
    public Task<Edition> Resolve(string id, Edition edition, CancellationToken ct) => Task.FromResult(edition);
    public Task<RemoteFile> Fetch(string id, Edition? version, CancellationToken ct)
    {
        Downloads++;
        return Task.FromResult(new RemoteFile(version ?? Version(Number), Data(version == null ? Number : int.Parse(version.ContentId))));
    }
    public Task<bool> IsForward(string id, Edition installed, Edition next, CancellationToken ct) => Task.FromResult(true);
}
