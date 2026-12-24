#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using VideoDownload.Core;
using VideoDownload.Infrastructure;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Manifests;
using VideoDownload.Providers.Bimsa;
using VideoDownload.Providers.Slmath;

static void Check(bool valid, string message)
{
    if (!valid) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}

static async Task Fails<T>(Func<Task> run, string message) where T : Exception
{
    try { await run(); }
    catch (T) { Check(true, message); return; }
    throw new Exception(message);
}

var folder = Directory.CreateTempSubdirectory("shiliu-bimsa-");
try
{
    const string page = "https://bimsa.net/bimsavideo.html?id=52716.mp4";
    const string direct = "https://bimsa.net/class/postVideo.php?id=52716.mp4";
    var data = new LocalData(folder.FullName);
    var workspace = new Workspace(new WorkspaceFile(data), new OutputStorage());
    var bin = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR") ?? LocalData.Default().Location("tools/8.1.2");
    workspace.Data.MediaToolDirectory = bin;
    var handler = new Responses();
    var budget = new Budget();
    using var client = new BimsaClient(budget, handler);
    var site = new BimsaSite(client, new MediaTools(data, workspace.Preferences));
    var sites = new Sites([site], [], new InputRouting(WebInputs.Candidates));
    var resolver = new InputResolver(sites);
    Check(resolver.Prepare($"讲座 {page}，{direct}。").Select(r => r.Source.Site).SequenceEqual(["bimsa","bimsa"])
        && !site.Matches(page.Replace(".net", ".net.evil.org")) && !site.Matches(page.Replace("://", "://x@"))
        && !site.Matches(page + "&id=1") && !site.Matches(page.Replace(".mp4", ".pdf"))
        && !site.Matches("https://bimsa.net/web/activities.html"), "单讲和分享文案不误认全站索引");
    var catalog = await site.Resolve(page, default);
    Check((await site.Resolve(direct, default)).Key == catalog.Key && catalog.Source == page
        && (await site.Resolve(page[..^4], default)).Key == catalog.Key
        && (await site.Resolve(page.Replace(".mp4", ".MP4"), default)).Key == catalog.Key
        && catalog.Title == "2025-06-20 当前讲次", "三种入口规范化，精确匹配 cid");
    var selection = new Selection(catalog);
    var file = catalog.Root.File!;
    var result = await Preflight.Check(selection, folder.FullName, sites, workspace, default);
    var output = result.Ready.Single().Output;
    Check(output.File == new ResourceRef("bimsa", "v1:video:52716") && output.Options == new Options()
        && result.RequiredBytes == handler.Video.Length && output.Path.EndsWith(".mp4")
        && budget.Bytes == handler.Sent && !budget.Busy, "单文件预检与共享预算");

    const string activity = "https://bimsa.net/activity/AI-MatRes/";
    Check(site.Matches(activity) && site.Matches(activity.TrimEnd('/')) && !site.Matches(activity + "other/")
        && !site.Matches(activity.Replace("AI-MatRes", "AI%2FB")) && !site.Matches(activity + "?token=hidden")
        && resolver.Prepare("课程 " + activity).Single().Source.Site == site.Id, "活动目录仅匹配单层官网路径");
    var course = await site.Resolve(activity.TrimEnd('/'), default);
    handler.Page = Responses.Html.Replace("\"当前讲次\"", "\"当前讲次\",\"Folder\":\"AI-MatRes\"");
    var lecture = new Selection(await site.Resolve(page, default)).Plan(folder.FullName);
    Check(lecture.Count == 2 && lecture[0].Output == output &&
        lecture[1].Output.File == course.Root.Children.First().File!.Reference,
        "独立播放页经活动反查后附同版课程说明，不增加其他讲次");
    handler.Activity = Responses.Course.Replace("52716.mp4", "52717.mp4");
    Check(new Selection(await site.Resolve(page, default)).Plan(folder.FullName).Single().Output == output,
        "活动页没有当前视频时不附加无关说明");
    handler.Activity = "missing";
    Check(new Selection(await site.Resolve(page, default)).Plan(folder.FullName).Single().Output == output,
        "活动信息不可用不阻塞独立视频");
    handler.Activity = Responses.Course;
    handler.Page = Responses.Html;
    var selected = new Selection(course);
    var entries = selected.Plan(folder.FullName);
    var upcoming = course.Root.Walk().Single(n => n.Note == "仅排期，暂无视频");
    var videoGroup = course.Root.Children.Single(x => x.Id == "videos");
    Check(course.Source == activity && course.Title == "示例课程" && entries.Count == 3
        && entries[0].Output.Path == Path.Combine(folder.FullName, "示例课程", "综合.md")
        && entries[1].Output.Path.EndsWith(Path.Combine("视频", "01-01 52716.mp4"))
        && entries[1].Output.File == output.File && entries[2].Output.Path.EndsWith(Path.Combine("课件", "01-01 52716.pdf"))
        && entries[2].Output.File.Key == "v1:note:52716.pdf", "综合与两个子目录复用原有单文件键");
    Check(videoGroup.Children.Count == 2 && videoGroup.Children.First() == upcoming && upcoming.File == null
        && !upcoming.HasMore && !selected.Picked(upcoming, selected.Effective()), "保留排期和顺序，默认全选也不下载空日期");
    selected.Select("videos");
    selected.Toggle(upcoming, true, true);
    Check(selected.Plan(folder.FullName).Single().Output.File == output.File, "视频范围和手动切换均排除排期");
    selected.Select(upcoming.Id);
    Check(selected.Plan(folder.FullName).Count == 0, "排期自身不产生文件");
    selected.Select("notes");
    Check(selected.Plan(folder.FullName).Single().Output.File == entries[2].Output.File, "课件范围只包含课件");
    selected.Select(course.Root.Id);
    var all = await Preflight.Check(selected, folder.FullName, sites, workspace, default);
    Check(all.Ready.Count == 3 && all.Problems.Count == 0 && budget.Bytes == handler.Sent, "全选按有效文件预检并遵守共享预算");
    handler.MissingPdf = true;
    var partialCourse = await Preflight.Check(selected, folder.FullName, sites, workspace, default);
    Check(partialCourse.Ready.Count == 2 && partialCourse.Problems.Single().Contains("404")
        && partialCourse.Ready.All(x => x.Node.File!.TypeId != "note"), "官网失效课件单独报错，保留视频和综合资料");
    handler.MissingPdf = false;
    var overview = entries[0].Output;
    var markdown = (await site.Preview(entries[0].Node.File!, new(), default))!.Text!;
    Check(markdown.Contains("第一周\n\n第二周") && markdown.Contains("讲者甲") && markdown.Contains("Tue")
        && markdown.Contains("仅排期") && markdown.Contains(page) && markdown.Contains("/doc/notes/52716.pdf")
        && !markdown.Contains("private") && !markdown.Contains("<script"), "综合资料含日程、讲师和资源索引，排除脚本及会议凭据");
    var work = Directory.CreateDirectory(Path.GetDirectoryName(overview.Path)!).FullName;
    await site.Download(overview, work, false, new Meter(), default);
    Check(File.ReadAllText(overview.Path) == markdown, "综合文件与预览一致");
    handler.Activity = Responses.Course.Replace("第一周", "新内容");
    await Fails<InvalidDataException>(() => site.Download(overview, work, false, new Meter(), default), "官网更新后不混用旧版清单");
    handler.Activity = Responses.Course.Replace("videos:", "removed:");
    await Fails<InvalidDataException>(() => site.Resolve(activity, default), "缺少预期数组时不静默缺项");
    handler.Activity = Responses.Course.Replace("AI-MatRes", "different");
    await Fails<InvalidDataException>(() => site.Resolve(activity, default), "拒绝活动目录错配");
    handler.Activity = Responses.Course.Replace("\"52716.mp4\"", "null").Replace("\"52716.pdf\"", "null");
    var onlyDates = await site.Resolve(activity, default);
    Check(new Selection(onlyDates).Plan(work).Single().Node.Id == "overview"
        && onlyDates.Root.Walk().Count(n => n.Note != null) == 4 && onlyDates.Scopes.Length == 2,
        "仅有排期时仍能浏览日期，下载范围仅含综合资料");
    handler.Activity = """
        let detailJSON = [{"ID":"9","Folder":"AI-MatRes","Title":"研讨班","Notes Public":1,"Video Public":"1"}];
        let talkJSON = [
          {"ID":"1","Title":"晚场","Speaker":"乙","Date":"2025-01-02","Notes":"52716.pptx","Video":null},
          {"ID":"2","Title":"早场","Date":"2025-01-01","Video":"52716.mp4","Notes":null}];
        """;
    var seminar = await site.Resolve(activity, default);
    Check(new Selection(seminar).Plan(work).Count == 3
        && seminar.Root.Children[1].Children.First().Title.Contains("早场")
        && seminar.Root.Children[1].Children.Last().File == null, "研讨班按报告时间排序，课件无需对应视频");
    handler.Activity = """
        let details = [{"ID":"9","Folder":"AI-MatRes","Title":"工作坊","Notes Public":"1","Video Public":"1"}];
        let talks = [{"ID":"1","Video":"1.mp4","Notes":"1.pdf","Video Public":0,"Notes Public":"1"},
                     {"ID":"2","Video":"2.mp4","Notes":"2.pdf","Video Public":"1","Notes Public":null},
                     {"ID":"3","Video":"3.mp4","Notes":"3.pdf","Notes Public":"0"}];
        """;
    var workshop = await site.Resolve(activity, default);
    Check(new Selection(workshop).Plan(work).Skip(1).Select(x => x.Output.File.Key)
        .SequenceEqual(["v1:video:2", "v1:note:1.pdf"]), "会议按每场报告分别核对公开标志");
    handler.Activity = Responses.Course.Replace("\"52716.mp4\"", "\"52716.MP4\"");
    var upperCourse = await site.Resolve(activity, default);
    var upperEntries = new Selection(upperCourse).Plan(work);
    Check(upperEntries.Count == 3 && upperCourse.Root.Walk().All(n => n.Note != "暂不支持 MP4")
        && upperEntries.Any(x => x.Output.File == output.File), "活动页大写 MP4 标识按视频识别");
    handler.Activity = Responses.Course;

    const string note = "https://bimsa.net/doc/notes/52716.pdf";
    var pdf = await site.Resolve(note + "?id=0.8247698998705896", default);
    Check(pdf.Source == note && (await site.Resolve(note, default)).Key == pdf.Key
        && pdf.Key != catalog.Key && pdf.Root.File!.Reference == new ResourceRef(site.Id, "v1:note:52716.pdf")
        && !site.Matches(note + "?token=private") && !site.Matches(note.Replace("/notes/", "/notes/p/"))
        && !site.Matches(note + ".exe"), "课件去除随机参数，拒绝受限路径，与同一讲视频分开判重");
    Check(resolver.Prepare($"{page}\n{note}?id=0.8247698998705896").Select(x => x.Source.Site)
        .SequenceEqual(["bimsa", "bimsa"]), "同一讲的视频和课件可分行输入");
    var slides = await site.Resolve(note.Replace(".pdf", ".pptx"), default);
    var shelf = new ManifestLibrary(new ManifestFiles(data));
    var path = data.Location("course.json");
    File.WriteAllText(path, """
        {"schemaVersion":1,"id":"bimsa-courses-through-2025","title":"BIMSA 录像课程","revision":"2025",
         "items":[{"type":"group","id":"year","title":"2025","children":[
          {"type":"group","id":"course-9","title":"示例课程","url":"https://bimsa.net/activity/AI-MatRes/",
           "description":"讲师｜甲\n\n课程简介 / Abstract\n数学与物理\nEnglish overview\n\n教学大纲 / Syllabus\n第一周",
           "tags":["几何"],"children":[
            {"type":"group","id":"videos","title":"录像","children":[
              {"type":"source","id":"video","title":"第一讲","url":"https://bimsa.net/bimsavideo.html?id=52716.mp4"},
              {"type":"link","id":"web","title":"第二讲","url":"https://bimsa.net/bimsavideo.html?id=42.mov"}]},
            {"type":"group","id":"notes","title":"讲义","children":[
              {"type":"source","id":"pdf","title":"第一讲","url":"https://bimsa.net/doc/notes/52716.pdf"}]}]},
          {"type":"group","id":"course-10","title":"另一门","children":[
            {"type":"link","id":"more","title":"参考","url":"https://bimsa.net/bimsavideo.html?id=43.mov"}]}]}]}
        """);
    var book = shelf.Open(path);
    var local = new ManifestDownloads(shelf, sites, resolver, [new SlmathOverview(), new BimsaOverview()]);
    sites.All.Add(local.Id, local);
    async Task<Selection> Open(string id)
    {
        var target = book.Document.Outline().Single(p => p.Node.Id == id).Node;
        var result = await resolver.Resolve(ManifestDownloads.Request(book, target, false), default);
        return new(((ResolvedInput)result).Catalog);
    }
    var before = handler.Sent;
    var rootPath = data.Location("library");
    var whole = await Open("course-9");
    var plan = whole.Plan(rootPath);
    var (info, summary) = plan.First();
    Check(plan.Count == 3 && summary.Path == Path.Combine(rootPath, "2025", "示例课程", "综合.md")
        && plan[1].Output.File == output.File && plan[2].Output.File == pdf.Root.File!.Reference
        && (await Open("year")).Plan(rootPath).Count(x => x.Node.File!.TypeId == "overview") == 2,
        "按年份或整课下载时，每门课程默认一份综合资料，官网参考链接不产生下载任务");
    var single = await Open("pdf");
    Check((await Open("videos")).Plan(rootPath).Select(x => x.Output).SequenceEqual([summary, plan[1].Output])
        && single.Plan(rootPath).Select(x => x.Output).SequenceEqual([summary, plan[2].Output]),
        "从分组和单份课件进入时共用课程根目录的说明，不选中其他文件");
    whole.Select(whole.Catalog.Scopes.Single(s => s.Label == "综合").Targets);
    var text = (await local.Preview(info.File!, new(), default))!.Text!;
    Check(whole.Plan(rootPath).Single().Output == summary && handler.Sent == before &&
        new[] { activity, page, note, "42.mov", "参考网页", "讲师｜甲", "数学与物理", "English overview",
            "第一周", "几何" }.All(s => text.Contains(s)) && !text.Contains("43.mov"),
        "综合资料可离线单选预览，完整保留介绍、分组和原址，不混入其他课程");
    var libraryState = new Workspace(new WorkspaceFile(new LocalData(data.Location("library-state"))), new OutputStorage());
    var check = await Preflight.Check(single, rootPath, sites, libraryState, default);
    var queue = new DownloadQueue(sites, libraryState, new TemporaryCleanup(libraryState, new TemporaryDirectory()));
    Check(check.Ready.Count == 2 && check.KnownBytes == Encoding.UTF8.GetByteCount(text) + handler.Pdf.Length
        && queue.CommitSelection(single, check, rootPath) == QueueResult.Applied, "综合与课件一起预检、提交");
    shelf.Load();
    // 控制台没有桌面同步上下文，等上一个文件完成清理和快照保存后再补位。
    foreach (var queued in queue.Jobs.Single().Files)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged()
        {
            if (queue.Idle && queued.State != Status.Waiting) done.TrySetResult();
        }
        queue.Changed += OnChanged;
        queue.Pump();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        queue.Changed -= OnChanged;
    }
    Check(queue.Jobs.Single().Files.All(f => f.State == Status.Completed)
        && File.ReadAllBytes(summary.Path).SequenceEqual(Encoding.UTF8.GetBytes(text))
        && File.ReadAllBytes(plan[2].Output.Path).SequenceEqual(handler.Pdf), "重载后队列实际发布 UTF-8 说明与课件");
    var again = await Preflight.Check(whole, rootPath, sites, libraryState, default);
    Check(again.Downloaded == 1 && again.Ready.Count == 0, "再下同课其他内容时按跳过已下载设置复用同版说明");
    File.AppendAllText(path, " ");
    await Fails<InvalidDataException>(() => local.Download(summary, work, false, new Meter(), default),
        "清单版本改变时拒绝生成旧版课程说明");
    handler.Status = HttpStatusCode.Forbidden;
    workspace.Data.MediaToolDirectory = data.Location("missing-tools");
    var documents = new Node("lecture", "一讲") { Children = { pdf.Root, slides.Root } };
    var docs = await Preflight.Check(new(new Catalog("bimsa", "讲义", note, null, documents, null,
        ["lecture"], [], [])), folder.FullName, sites, workspace, default);
    Check(docs.Ready.Count == 2 && docs.RequiredBytes == handler.Pdf.Length + handler.Slides.Length
        && docs.LoginSites.Count == 0, "视频不可访问时同讲两种课件独立预检");
    var document = docs.Ready.Single(x => x.Output.Path.EndsWith(".pdf")).Output;
    var presentation = docs.Ready.Single(x => x.Output.Path.EndsWith(".pptx")).Output;
    Task Save(Output target) => site.Download(target, folder.FullName, true, new Meter(), default);
    await Save(document);
    await Save(presentation);
    Check(File.ReadAllBytes(document.Path).SequenceEqual(handler.Pdf)
        && File.ReadAllBytes(presentation.Path).SequenceEqual(handler.Slides)
        && handler.Sent == budget.Bytes && !budget.Busy, "课件直接下载，保留原字节，无需登录或媒体工具");
    await Fails<InvalidDataException>(() => Save(document with { Path = presentation.Path }), "课件不能跨后缀保存");
    handler.Pdf = "%PDF-1.7\nincomplete"u8.ToArray();
    await Fails<InvalidDataException>(() => Save(document), "拒绝缺少尾标记的 PDF");
    handler.Pdf = "<html>denied</html>"u8.ToArray();
    await Fails<InvalidDataException>(() => site.Inspect(pdf.Root.File!, new(), default), "拒绝伪装成课件的网页");
    handler.Slides = Responses.Zip(false);
    await Fails<InvalidDataException>(() => Save(presentation), "拒绝普通 ZIP 冒充 PPTX");
    handler.Status = HttpStatusCode.OK;
    workspace.Data.MediaToolDirectory = bin;
    foreach (var bad in new[] { "cid = 4;", "source.src = other;", "list = [];", "list = [invalid];" })
    {
        handler.Page = string.Join('\n', Responses.Html.Split('\n').Select(l => l.StartsWith(bad.Split(' ')[0]) ? bad : l));
        await Fails<InvalidDataException>(() => site.Resolve(page, default), "拒绝失配或失效页面 " + bad);
    }
    handler.Page = Responses.Html.Replace("52716.mp4", "52717.mp4");
    await Fails<InvalidDataException>(() => site.Inspect(file, new(), default), "预检复查文件标识");
    handler.Page = Responses.Html.Replace("\"42\"", "\"52716\"");
    await Fails<InvalidDataException>(() => site.Resolve(page, default), "拒绝重复讲次标识");
    handler.Page = Responses.Html.Replace("\"52716.mp4\"", "\"52716.mp4\",\"Video Public\":\"0\"");
    await Fails<InvalidDataException>(() => site.Resolve(page, default), "拒绝明确标为非公开的视频");
    handler.Page = Responses.Html;
    handler.Page = Responses.Html.Replace("\"Video\":\"52716.mp4\"", "\"Video\":\"52716.MP4\"");
    Check(await site.Inspect(file, new(), default) is { Access: Access.Allowed },
        "播放页大写 Video 标识与当前讲次匹配");
    handler.Page = Responses.Html;
    handler.WrongRange = true;
    await Fails<InvalidDataException>(() => site.Inspect(file, new(), default), "预检拒绝起点不匹配的区间");
    handler.WrongRange = false;
    handler.Status = HttpStatusCode.Forbidden;
    Check(await resolver.Resolve(resolver.Prepare(page).Single(), default) is InputFailure { LoginSite: null },
        "访客无权时不触发登录");
    handler.Status = HttpStatusCode.Redirect;
    await Fails<InvalidDataException>(() => site.Resolve(page, default), "不跟随陌生跳转");
    handler.Status = HttpStatusCode.OK;
    handler.Video = Encoding.UTF8.GetBytes("<html>login required</html>");
    await Fails<InvalidDataException>(() => site.Inspect(file, new(), default), "拒绝伪装成视频的 HTML");
    await Fails<InvalidDataException>(() => site.Inspect(file, new(Media: new()), default), "拒绝不适用的规格");
    Task Download(bool restart = false, IProgress<Transfer>? progress = null, CancellationToken ct = default) =>
        site.Download(output, folder.FullName, restart, progress ?? new Meter(), ct);
    await Fails<InvalidDataException>(() => site.Download(output with { Path = output.Path + ".mkv" },
        folder.FullName, false, new Meter(), default), "执行时复查后缀");

    if (!MediaTools.HasPair(bin)) throw new Exception("请设置 SHILIU_FFMPEG_DIR");
    var sample = data.Location("sample.mp4");
    var config = new ProcessStartInfo(Path.Combine(bin, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"))
        { UseShellExecute = false, CreateNoWindow = true };
    foreach (var arg in new[] { "-v","error","-f","lavfi","-i","testsrc2=size=320x180:rate=25",
        "-f","lavfi","-i","sine=frequency=440","-t","1","-c:v","libx264","-preset","ultrafast",
        "-c:a","aac",sample }) config.ArgumentList.Add(arg);
    using var process = Process.Start(config)!;
    await process.WaitForExitAsync();
    handler.Video = File.ReadAllBytes(sample);
    handler.Page = Responses.Html.Replace("52716.mp4", "52716.mkv");
    await Fails<InvalidDataException>(() => Download(), "下载前再次核对官网播放源");
    handler.Page = Responses.Html;
    handler.Extra = 50;
    await Fails<InvalidDataException>(() => Download(), "传输截断不发布");
    handler.Extra = 0;
    using var stop = new CancellationTokenSource();
    await Fails<OperationCanceledException>(() => Download(true, new Meter(p =>
    {
        if (p.Received > 0 && p.Recovery == Recovery.Restart) stop.Cancel();
    }), stop.Token), "暂停单连接传输");
    var partial = new FileInfo(output.Path).Length;
    await Fails<RestartRequired>(() => Download(), "无版本断点须确认重下");
    Check(partial > 0 && new FileInfo(output.Path).Length == partial, "未确认时保留断点");
    await Download(true);
    Check(File.ReadAllBytes(output.Path).SequenceEqual(handler.Video) && !budget.Busy,
        "确认后完整重下，真实 FFprobe 校验，原字节不变");
    handler.Video = handler.Video[..24];
    await Fails<InvalidDataException>(() => Download(true), "仅有文件头不能通过媒体校验");

    // 同一任务的独立文件按处理方声明并行传输。
    var parallelRoot = Directory.CreateDirectory(Path.Combine(folder.FullName, "parallel")).FullName;
    var parallelData = new LocalData(Directory.CreateDirectory(Path.Combine(folder.FullName, "parallel-state")).FullName);
    var parallelWorkspace = new Workspace(new WorkspaceFile(parallelData), new OutputStorage());
    var parallelBudget = new Bandwidth();
    var parallelHandler = new ParallelResponses();
    using var parallelClient = new BimsaClient(parallelBudget, parallelHandler);
    var parallelSite = new BimsaSite(parallelClient, new MediaTools(data, workspace.Preferences));
    var parallelSites = new Sites([parallelSite], []);
    var cleanup = new TemporaryCleanup(parallelWorkspace, new TemporaryDirectory());
    var parallelQueue = new DownloadQueue(parallelSites, parallelWorkspace, cleanup, parallelBudget);
    var settings = parallelWorkspace.Data;
    int id = 52716;
    foreach (var (jobs, files, ranges, expected) in new[]
    {
        (1, 4, 1, 4), (1, 4, 2, 4), (1, 4, 4, 4),
        (2, 4, 1, 8), (2, 4, 2, 8), (2, 2, 4, 4), (3, 4, 2, 8)
    })
    {
        settings.Parallel = jobs;
        settings.FilesPerJob = files;
        settings.RangesPerFile = ranges;
        parallelBudget.Configure(settings);
        var batch = Enumerable.Range(0, jobs).Select(j => new Job
        {
            Title = $"并发 {j}", Source = "https://bimsa.net/doc/notes/52716.pdf",
            Site = "bimsa", Directory = parallelRoot,
            Files = [.. Enumerable.Range(0, files).Select(_ => new Entry(new(
                new("bimsa", $"v1:note:{++id}.pdf"), Path.Combine(parallelRoot, $"{id}.pdf"), new())))]
        }).ToArray();
        settings.Jobs.AddRange(batch);
        var batchFiles = batch.SelectMany(j => j.Files).ToArray();
        parallelQueue.Pump();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        bool Ready(int remaining) => parallelHandler.Active == Math.Min(expected, remaining)
            && batchFiles.Count(f => f.State == Status.Running && f.Phase == TransferPhase.Downloading) == Math.Min(expected, remaining)
            && batchFiles.Count(f => f.State == Status.Running && f.Phase == TransferPhase.WaitingForConnection) == Math.Max(0, remaining - expected);
        while (!Ready(batchFiles.Length))
        {
            if (timeout.IsCancellationRequested)
                throw new Exception($"并发超时 {jobs}/{files}/{ranges} {parallelQueue.StorageError} " +
                    string.Join(", ", batchFiles.Select(f => $"{f.State}/{f.Phase}/{f.Error}")));
            await Task.Delay(10);
        }
        Check(batchFiles.All(f => f.State == Status.Running),
            $"BIMSA {jobs} 任务 × {files} 文件，分块 {ranges}，传输 {expected}，等待连接 {batchFiles.Length - expected}");
        // 控制台无 UI 同步上下文，逐个放行并核对等待中的请求自动补位。
        for (int remaining = batchFiles.Length - 1; remaining >= 0; remaining--)
        {
            var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnRetired()
            {
                if (!cleanup.Busy && batchFiles.Count(f => f.Done) == batchFiles.Length - remaining)
                    retired.TrySetResult();
            }
            parallelQueue.Changed += OnRetired;
            parallelHandler.Release.Release();
            await retired.Task.WaitAsync(timeout.Token);
            parallelQueue.Changed -= OnRetired;
            while (!Ready(remaining)) await Task.Delay(10, timeout.Token);
        }
        Check(parallelQueue.Idle && batch.All(j => j.Finished != null)
            && batchFiles.All(f => f.State == Status.Completed && File.Exists(f.Output.Path)), "各文件独立校验、发布和清理");
    }
}
finally { folder.Delete(true); }

sealed class Meter(Action<Transfer>? callback = null) : IProgress<Transfer>
{
    public void Report(Transfer value) => callback?.Invoke(value);
}

sealed class Budget : ITransferBudget, IDisposable
{
    public int MiB => 0;
    public long Bytes;
    public bool Busy;
    public Task<IDisposable> Acquire(string host, CancellationToken ct, TransferPurpose purpose)
    {
        if (Busy || host != "bimsa.net") throw new Exception("响应未释放或主机不符");
        Busy = true;
        return Task.FromResult<IDisposable>(this);
    }
    public Task Wait(int bytes, CancellationToken ct)
    {
        if (!Busy) throw new Exception("未申请配额");
        Bytes += bytes;
        return Task.CompletedTask;
    }
    public void Dispose() => Busy = false;
}

sealed class ParallelResponses : HttpMessageHandler
{
    private int active;
    public int Active => Volatile.Read(ref active);
    public SemaphoreSlim Release { get; } = new(0);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (!request.RequestUri!.AbsoluteUri.StartsWith("https://bimsa.net/doc/notes/"))
            throw new Exception("出现未预期的地址");
        Interlocked.Increment(ref active);
        try
        {
            await Release.WaitAsync(ct);
            var bytes = "%PDF-1.7\nsample\n%%EOF\n"u8.ToArray();
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            response.Content.Headers.ContentType = new("application/pdf");
            response.Content.Headers.ContentLength = bytes.Length;
            return response;
        }
        finally { Interlocked.Decrement(ref active); }
    }
}

sealed class Responses : HttpMessageHandler
{
    public const string Course = """
        detailJSON = {"ID":"1857","Folder":"AI-MatRes","Category":"Course","Title":"示例课程","Syllabus":"第一周<br>第二周",
        "Reference":"文献 ] } ; <script>private</script>","Organizer":"[{\"Name\":\"讲者甲\"}]",
        "Schedule":"[{\"Weekday\":\"Tue\",\"Online PW\":\"private\"}]","Video Public":"1","Notes Public":"1"};
        data: {notes: [{"ID":"52716.pdf","Date":"01-01"}]}
        data: {videos: [{"ID":null,"Date":"12-31"},{"ID":"52716.mp4","Date":"01-01"},{"ID":"52716.mp4","Date":"01-01"}]}
        """;
    public string Activity = Course;
    public const string Html = """
        source.src = "/class/postVideo.php?id="+ido;//"/video/"+ido;
        cid = 52716;
        list = [{"ID":"42","Video":"42.mp4"},{"ID":"52716","Date":"2025-06-20","Title":"当前讲次","Video":"52716.mp4"}];
        """;
    public string Page = Html;
    public HttpStatusCode Status = HttpStatusCode.OK;
    public byte[] Video = "....ftypmp42...."u8.ToArray();
    public byte[] Pdf = "%PDF-1.7\nsample\n%%EOF\n"u8.ToArray();
    public byte[] Slides = Zip(true);
    public static byte[] Zip(bool slides)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            using (var file = zip.CreateEntry("[Content_Types].xml").Open()) file.Write("<Types/>"u8);
            if (slides)
            {
                using var file = zip.CreateEntry("ppt/presentation.xml").Open();
                file.Write("<presentation/>"u8);
            }
        }
        return buffer.ToArray();
    }
    public int Extra;
    public bool WrongRange;
    public bool MissingPdf;
    public long Sent;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Method != HttpMethod.Get || request.Headers.Contains("Cookie") || request.Headers.Authorization != null)
            throw new Exception("只允许匿名 GET");
        var response = new HttpResponseMessage(Status);
        switch (request.RequestUri!.AbsoluteUri)
        {
            case "https://bimsa.net/activity/AI-MatRes/":
                response.Content = new StringContent(Activity);
                break;
            case "https://bimsa.net/bimsavideo.html?id=52716.mp4":
                response.Content = new StringContent(Page);
                break;
            case "https://bimsa.net/doc/notes/52716.pdf":
                if (MissingPdf) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                FileResponse(Pdf, "application/pdf");
                break;
            case "https://bimsa.net/doc/notes/52716.pptx":
                FileResponse(Slides, "application/octet-stream");
                break;
            case "https://bimsa.net/class/postVideo.php?id=52716.mp4":
                FileResponse(Video, "video/*");
                break;
            default: throw new Exception("出现未预期的地址");
        }
        Sent += response.Content.Headers.ContentLength!.Value;
        return Task.FromResult(response);

        void FileResponse(byte[] bytes, string mime)
        {
            bool probe = request.Headers.Range?.ToString() == "bytes=0-11";
            response.StatusCode = probe ? HttpStatusCode.PartialContent : HttpStatusCode.OK;
            response.Content = new ByteArrayContent(probe ? bytes[..12] : bytes);
            response.Content.Headers.ContentType = new(mime);
            if (probe) response.Content.Headers.ContentRange = WrongRange
                ? new(1, 12, bytes.Length) : new(0, 11, bytes.Length);
            else response.Content.Headers.ContentLength = bytes.Length + Extra;
        }
    }
}
