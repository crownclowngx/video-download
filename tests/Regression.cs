#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.Security.Cryptography;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Providers.Bilibili;

var dir = Directory.CreateTempSubdirectory("shiliu-test-").FullName;
var local = new LocalData(dir);
static void Check(bool condition, string name)
{
    if (!condition)
        throw new Exception(name);
    Console.WriteLine("PASS " + name);
}

var file = new Resource("test", "a", "正文", "pdf", "item", "份", TypeId: "document");
var root = new Node("root", "根") { Folder = "root" };
var parent = root;
for (int i = 0; i < 6; i++)
{
    var next = new Node("level" + i, "层" + i);
    parent.Children.Add(next);
    parent = next;
}
parent.Children.Add(
    new Node("self", "正文")
    {
        File = file,
        LoadPage = _ => Task.FromResult(new ChildPage([
            new("extra", "附件") { File = file with { Key = "b", Extension = "zip" } },
        ])),
    }
);
var s = new Selection(
    new("test", "根", "source", null, root, "self", ["root"], [], [new("root", "按根目录")])
);
s.Toggle(parent.Children[0], false, true);
await s.ResolveSelected(default);
Check(s.Plan(dir).Single().Output.File.Key == "b", "选择例外与延迟加载");
s.Select("self", "root");
Check(s.Plan(dir).Count == 2, "重叠子树不重复计数");
s.Folders.Clear();
Check(s.Plan(dir).All(r => Path.GetDirectoryName(r.Output.Path) == dir), "树深度与保存目录独立");
s.Enable(file.Kind, false);
Check(s.Plan(dir).Count == 0, "类型过滤");
Check(Selection.Safe("../x") != "../x" && Selection.Safe("con") == "_con", "文件名清理");

// 使用固定响应验证服务端拒绝。第二个条目应直接收到相同提示，不重复请求，也不要求扫码。
var blocked = new Responses { Block = true };
using (var limited = new BiliApi(blocked))
{
    var resolver = new BiliCatalog(limited);
    var rejected = 0;
    foreach (var id in new[] { "av2", "av3" })
    {
        try
        {
            await resolver.Resolve(id, default);
        }
        catch (Exception e) when (e is not LoginRequired && e.Message.Contains("HTTP 412"))
        {
            rejected++;
        }
    }
    Check(rejected == 2 && blocked.Requests == 1, "站点临时拒绝时停止批量请求并保留登录状态");
}

var handler = new Responses();
using var api = new BiliApi(handler);
var transfer = new BiliTransfer(api, new Bandwidth(), new OutputStorage());
var workspace = new Workspace(new WorkspaceFile(local), new OutputStorage());
var site = new BiliSite(api, new BiliCatalog(api), transfer, new MediaTools(local, workspace.Preferences));
var catalog = await site.Resolve("https://www.bilibili.com/video/BV1xx411c7mD?p=2", default);
var selected = new Selection(catalog);
Check(
    selected.Plan(dir).Single().Node.Title == "第二节" && catalog.Scopes.Length == 3,
    "合集准确定位到指定分 P"
);
selected.Select(catalog.Scopes[1].Targets);
Check(selected.Plan(dir).Count == 2, "整条视频");
selected.Select(catalog.Scopes[2].Targets);
await selected.ResolveSelected(default);
Check(selected.Plan(dir).Count == 4, "合集补全其他视频的分 P");
var episode = await site.Resolve("ep82", default);
Check(new Selection(episode).Plan(dir).Single().Node.Title == "第二集", "剧集入口");
Check((await site.Resolve("md20", default)).Root.Children.Count == 2, "媒体编号转整季");
Check((await site.Resolve("ss10", default)).Root.Children.Count == 2, "整季入口");
Check(!site.Matches("https://example.com/video/BV1xx411c7mD"), "拒绝无关站点");
Check(site.ExtractInputs("分享地址 https://m.bilibili.com/video/BV1xx411c7mD?p=02，另见EP82")
    .SequenceEqual(["https://m.bilibili.com/video/BV1xx411c7mD?p=02", "EP82"]), "分享文本及移动链接");
var shortLink = await site.Resolve("https://b23.tv/test", default);
Check(shortLink.Source == catalog.Source, "短链与移动端规范化到同一分 P");
var collection = await site.Resolve("https://space.bilibili.com/88/lists/37?type=season", default);
Check(collection.Root.Children.Count == 2 && collection.Root.HasMore, "独立合集首批与游标");
await collection.Root.Expand(default);
Check(collection.Root.Children.Select(n => n.Id).SequenceEqual(["v1", "v2", "v3"])
    && !collection.Root.HasMore, "跨页重复作品仅保留一次");
Check((await site.Resolve("https://space.bilibili.com/88/channel/seriesdetail?sid=37", default))
    .Root.Children.Single().Title == "系列投稿", "独立系列入口");
var guarded = new Selection(await site.Resolve(collection.Source, default));
handler.CollectionLogin = true;
try { await guarded.Expand(guarded.Catalog.Root, default); throw new Exception("第二页应要求登录"); }
catch (LoginRequired e) { Check(e.Site == "bili", "合集第二页发现登录依赖"); }
handler.CollectionLogin = false;
handler.NewCollection = true;
await guarded.RefreshIdentity("bili", default);
await guarded.Expand(guarded.Catalog.Root, default);
Check(guarded.Catalog.Root.Children.Select(n => n.Id).SequenceEqual(["v4", "v2", "v3"]),
    "合集换号重查首页，丢弃旧账号条目和去重记录");
handler.NewCollection = false;
var categorized = await site.Resolve("ep98", default);
Check(categorized.Root.Children.Select(n => n.Title).SequenceEqual(["正片", "特别篇", "附加内容"])
    && new Selection(categorized).Plan(dir).Single().Node.Title == "特别篇"
    && categorized.Root.Children[2].Walk().All(n => n.File == null), "剧集分类、特别篇定位与未发布");
var media = selected.Plan(dir)[0].Node.File!;
Check((await site.Inspect(media, new(), default)) is { Bytes: 12, TemporaryBytes: 12 },
    "多段媒体由策略声明合并暂存空间");
var firstMedia = selected.Plan(dir)[0].Node;
selected.SetBatch(media, new(Media: new(Container: "MKV")));
selected.Override(firstMedia, new(Media: new(Mode: MediaMode.Audio, Audio: "FLAC", QualityLimit: 720)));
var biliPlan = selected.Plan(dir);
Check(biliPlan[0].Output.Path.EndsWith(".flac") && biliPlan[0].Output.Options.Media!.QualityLimit == 0
    && biliPlan.Skip(1).All(p => p.Output.Path.EndsWith(".mkv")), "B 站批量 MKV 与单文件 FLAC");
selected.Override(firstMedia, null);
foreach (var (codec, ext) in new[] { ("", "m4a"), ("AAC", "m4a"), ("E-AC-3", "eac3") })
{
    selected.SetBatch(media, new(Media: new(MediaMode.Audio, Audio: codec)));
    Check(selected.Plan(dir).All(p => p.Output.Path.EndsWith("." + ext)), "B 站音频后缀 " + ext);
}
Check((await site.Inspect(media, new(Media: new(Container: "unknown")), default)).Access == Access.Denied,
    "拒绝不支持的容器");
handler.Preview = true;
Check((await site.Inspect(media, new(), default)).Access == Access.Denied, "拒绝试看");
handler.Preview = false;
foreach (var (payload, reason) in new[]
{
    ("""{"play_view_business_info":{"is_preview":true}}""", "试看"),
    ("""{"video_info":{"is_drm":true}}""", "DRM"),
    ("""{"video_info":{"rights":{"area_limit":1}}}""", "地区"),
    ("""{"play_view_business_info":{"need_pay":1}}""", "付费"),
})
{
    handler.PlayOverride = payload;
    var denied = await site.Inspect(media, new(), default);
    Check(denied.Access == Access.Denied && denied.Message.Contains(reason), "独立判断限制 · " + reason);
}
handler.PlayOverride = null;
handler.ServiceError = -101;
Check((await site.Inspect(media, new(), default)).Access == Access.Required, "显式登录返回进入待授权");
handler.ServiceError = 0;
handler.PhaseA = true;
var rate = await site.Inspect(media, new(Media: new(FrameRate: 29.97m)), default);
Check(rate.Access == Access.Allowed && rate.Estimated && rate.Media!.FrameRates!.Contains(60)
    && rate.Media!.AudioTracks!.Length == 2 && rate.Media!.AudioBitrates!.Contains(128000), "通用帧率、码率与音轨能力");
var english = rate.Media!.AudioTracks!.Single(t => t.Label.StartsWith("en")).Id;
var audioResult = await site.Inspect(media, new(Media: new(Mode: MediaMode.Audio, AudioTrack: english)), default);
Check(audioResult.Access == Access.Allowed && audioResult.Extension == "m4a"
    && audioResult.Bytes == 160000, "按稳定标识选择音轨");
Check((await site.Inspect(media, new(Media: new(FrameRate: 24)), default)).Access == Access.Denied
    && (await site.Inspect(media, new(Media: new(Audio: "FLAC")), default)).Access == Access.Denied
    && (await site.Inspect(media, new(Media: new(Container: "MKV", Audio: "FLAC")), default)).Access != Access.Denied,
    "明确帧率与容器组合校验");
Check((await site.Inspect(media, new(Media: new(Mode: MediaMode.Audio)), default)).Extension == "flac",
    "自动音频按实际音轨返回独立后缀");
var attachments = new Selection(await site.Resolve("av1?p=2", default));
await attachments.ResolveSelected(default);
var subs = attachments.Nodes.Where(n => n.File?.TypeId == "subtitle").ToArray();
Check(subs.Length == 2 && subs.Any(n => n.Label!.Contains("AI")), "多语言与 AI 字幕");
var subtitle = subs[0].File!;
var ass = await site.Preview(subtitle, new(Format: "ass"), default);
Check(ass!.Text!.Contains("[Events]") && ass.Text.Contains("Dialogue:"), "ASS 字幕预览");
var original = await site.Preview(subtitle, new(Format: "json"), default);
Check(original!.Text!.Contains("\"body\""), "原始字幕 JSON");
var danmaku = attachments.Nodes.First(n => n.File?.TypeId == "danmaku").File!;
Check((await site.Preview(danmaku, new(Format: "xml"), default))!.Text!.Contains("<i>")
    && (await site.Preview(danmaku, new(Format: "ass"), default))!.Text!.Contains("Dialogue:"), "弹幕 XML 和 ASS");
var chapter = attachments.Nodes.First(n => n.File?.TypeId == "chapters").File!;
Check((await site.Preview(chapter, new(), default))!.Text!.Contains("开场"), "独立章节预览");
handler.PhaseA = false;
var authLocal = new LocalData(Path.Combine(dir, "auth"));
var authResponses = new AuthorizationResponses();
using (var accountClient = new BiliApi(authResponses))
{
    var account = new BiliAuth(accountClient, authLocal);
    var steps = new List<LoginStep>();
    await account.Login(new LoginUpdates(steps.Add), default);
    Check(account.Account == "测试账号" && steps.Any(step => step.Image?.Length > 0), "扫码确认后验证身份");
    if (OperatingSystem.IsWindows())
    {
        using var restartedClient = new BiliApi(authResponses);
        var restartedAccount = new BiliAuth(restartedClient, authLocal);
        Check(await restartedAccount.Validate(default) && restartedAccount.Account == "测试账号",
            "本地受保护会话启动验证");
        authResponses.Busy = true;
        try
        {
            await restartedAccount.Validate(default);
            throw new Exception("临时失败应保留可重试异常");
        }
        catch (HttpRequestException) { }
        Check(restartedAccount.Account == "测试账号", "临时异常保留原登录身份");
        authResponses.Busy = false;
        authResponses.Expired = true;
        Check(!await restartedAccount.Validate(default) && restartedAccount.Account == null, "明确过期后清除会话");
    }
}
Check(
    BiliSite
        .Srt("""{"body":[{"from":1.25,"to":61.5,"content":"示例"}]}""")
        .Contains("00:00:01,250 --> 00:01:01,500"),
    "SRT 时间戳"
);

var temp = Path.Combine(dir, "data.part");
var urls = new[] { new Uri("https://media.example.test/test") };
Task Fetch(bool restart = false) =>
    transfer.Fetch(urls, temp, "v1", 0, restart, (_, _, _, _) => { }, default);
await Fetch();
Check(File.ReadAllText(temp) == "0123456789", "完整分段下载");
using (var cut = File.OpenWrite(temp))
    cut.SetLength(4);
var meta = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(temp + ".json"))!;
meta["Digest"] = null;
File.WriteAllText(temp + ".json", meta.ToJsonString());
foreach (var mode in new[] { "ignored", "changed", "wrong" })
{
    handler.Mode = mode;
    try
    {
        await Fetch();
        throw new Exception("错误响应写入文件");
    }
    catch (Exception ex) when (ex is RestartRequired or InvalidDataException) { }
    Check(File.ReadAllText(temp) == "0123", "拒绝错误断点 " + mode);
}
handler.Mode = "valid";
await Fetch();
Check(handler.Offset == 4 && File.ReadAllText(temp) == "0123456789", "从校验后的偏移量恢复");
var count = handler.Transfers;
await Fetch();
Check(handler.Transfers == count, "完整片段校验后免重下");
await File.WriteAllTextAsync(temp, "X123456789");
try
{
    await Fetch();
    throw new Exception("不应复用摘要已经变化的完整片段");
}
catch (RestartRequired) { }
Check(handler.Transfers == count && File.ReadAllText(temp) == "X123456789", "拒绝复用损坏片段");
await Fetch(restart: true);
Check(handler.Offset == 0 && File.ReadAllText(temp) == "0123456789", "确认后只重下损坏片段");
count = handler.Transfers;
handler.Mode = "transient";
await transfer.Fetch(urls, Path.Combine(dir, "retry.part"), "v1", 10, false, (_, _, _, _) => { }, default);
Check(handler.Transfers == count + 2, "短暂网络错误自动有限重试");
var noSpace = OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28;
Check(LocalData.Reason(new IOException("write error", noSpace)).Contains("磁盘空间不足"),
    "磁盘写入空间不足单独提示");

var job = new Job
{
    Title = "test",
    Site = "test", Source = "source",
    Directory = dir,
    Files =
    [
        new Entry(new(file.Reference, Path.Combine(dir, "main.pdf"), new())) { State = Status.Running },
        new Entry(new(file.Reference with { Key = "bad" }, Path.Combine(dir, "extra.pdf"), new()))
        {
            State = Status.Paused,
        },
    ],
};
workspace.Data.Jobs.Add(job);
workspace.Save();
var restored = new Workspace(new WorkspaceFile(local), new OutputStorage());
job = restored.Data.Jobs.Single();
Check(job.Files.All(e => e.State == Status.Paused), "重启后手动暂停和被中断项不自动启动");
var fake = new TestSite();
var queue = new DownloadQueue(new Sites([fake], []), restored, new TemporaryCleanup(restored, new TemporaryDirectory()));
var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
queue.Changed += () =>
{
    if (queue.Idle)
        completed.TrySetResult();
};
async Task Pump()
{
    completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    queue.Pump();
    await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
}
queue.Resume(job, Status.Paused);
await Pump();
await Pump();
Check(job.State == Status.Failed && File.Exists(job.Files[0].Output.Path), "附件失败保留主文件");
queue.Resume(job, Status.Failed);
await Pump();
Check(
    job.Finished != null
        && fake.MainCount == 1
        && new Workspace(new WorkspaceFile(local), new OutputStorage()).Data.Jobs[0].Finished != null,
    "仅补下失败文件并归档"
);
var published = new Entry(new(file.Reference, Path.Combine(dir, "published.pdf"), new())) { State = Status.Paused };
var interrupted = new Job { Title = "已经发布", Site = "test", Source = "source", Directory = dir, Files = [published] };
restored.Data.Jobs.Add(interrupted);
await File.WriteAllTextAsync(published.Output.Path, "published");
var publicationDir = Directory.CreateDirectory(Path.Combine(dir, ".shiliu-" + published.Id.ToString("N"))).FullName;
await File.WriteAllTextAsync(Path.Combine(publicationDir, "publication.json"), JsonSerializer.Serialize(new
{
    Length = new FileInfo(published.Output.Path).Length,
    Sha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(published.Output.Path))),
}));
queue.Resume(interrupted, Status.Paused);
await Pump();
Check(interrupted.Finished != null && fake.MainCount == 1
    && new Workspace(new WorkspaceFile(local), new OutputStorage()).Data.Jobs.Single(j => j.Id == interrupted.Id).Finished != null,
    "重启恢复已经验证并发布的文件");

restored.Data.Parallel = 1;
Job Papers(string label) => new()
{
    Title = label, Site = "docs", Source = "docs", Directory = dir,
    Files = Enumerable.Range(1, 2).Select(number =>
        new Entry(new(file.Reference, Path.Combine(dir, $"{label}-{number}.pdf"), new()))).ToList()
};
var large = Papers("A");
var small = Papers("B");
restored.Data.Jobs.AddRange([large, small]);
await Pump();
await Pump();
Check(large.Files[0].Done && small.Files[0].Done && !large.Files[1].Done, "同一空位按任务轮换，单次只发布一个文件");
queue.Prioritize(small);
await Pump();
Check(small.Finished != null && large.Finished == null, "手动优先控制下一次调度");
await Pump();

var phaseB = new ExtendedResponses();
using var extendedApi = new BiliApi(phaseB);
var extendedBudget = new Bandwidth();
var extended = new BiliSite(extendedApi, new BiliCatalog(extendedApi), new BiliTransfer(extendedApi, extendedBudget, new OutputStorage()),
    new MediaTools(local, restored.Preferences));
var expanded = extended.ExtractInputs("课 https://m.bilibili.com/cheese/play/ep730，歌曲au101\n歌单 https://www.bilibili.com/audio/am55").ToArray();
Check(expanded.Length == 3 && !extended.Matches("https://evil.test/audio/au101")
    && extended.Matches("https://live.bilibili.com/999"), "新增入口的分享文本、移动入口和站点约束");
try
{
    await extended.Resolve("https://live.bilibili.com/999", default);
    throw new Exception("不应生成实时直播下载项目");
}
catch (InvalidOperationException e) when (e.Message.Contains("直播仍在进行")) { }
var course = await extended.Resolve(expanded[0], default);
var courseFocus = course.Root.Walk().Single(n => n.Id == course.Focus);
var courseFile = courseFocus.Walk().Single(n => n.File?.Media == true).File!;
Check(course.Root.Children.Single().Title == "基础" && course.Focus == "course-lesson-730"
    && (await extended.Inspect(courseFile, courseFile.Profile!.Defaults, default)).Access == Access.Allowed,
    "课程专属路由、章节、课时定位和播放预检");
var pgc = await extended.Resolve("ep730", default);
Check(pgc.Source.Contains("/bangumi/"), "裸 EP 编号沿用番剧语义");
var paidLesson = course.Root.Walk().Single(n => n.Id == "course-lesson-731").Children[0].File!;
var previewNode = course.Root.Walk().Single(n => n.Id == "course-lesson-732");
var previewFile = previewNode.Children[0].File!;
Check((await extended.Inspect(paidLesson, paidLesson.Profile!.Defaults, default)).Access == Access.Denied
    && previewNode.Title.Contains("试看")
    && (await extended.Inspect(previewFile, previewFile.Profile!.Defaults, default)).Access == Access.Allowed,
    "付费课时权限与明确授权的试看分别处理");
phaseB.FullInsteadOfPreview = true;
Check((await extended.Inspect(previewFile, previewFile.Profile!.Defaults, default)).Access == Access.Denied,
    "旧试看任务遇到全片授权时要求重新确认");
phaseB.FullInsteadOfPreview = false;

var song = await extended.Resolve("au101", default);
var songFile = song.Root.Children.Single(n => n.File?.Media == true).File!;
var songOptions = songFile.Profile!.Defaults;
var songInfo = await extended.Inspect(songFile, songOptions, default);
var lyrics = song.Root.Children.Single(n => n.File?.TypeId == "lyrics").File!;
Check(songInfo.Extension == "m4a" && songInfo.Media!.AudioBitrates?.Single() == 192000
    && (await extended.Preview(lyrics, new(), default))?.Text?.Contains("示例歌词") == true
    && (await extended.Inspect(songFile, new(Media: songOptions.Media! with { Audio = "FLAC" }), default)).Access == Access.Denied,
    "原生音频规格、独立歌词预览及不可用的音质");
var menu = await extended.Resolve("am55", default);
Check(menu.Root.HasMore, "音频列表只加载首页");
await menu.Root.Expand(default);
Check(menu.Root.Walk().Count(n => n.File?.Media == true) == 2
    && menu.Root.Children.Any(n => n.Note?.Contains("失效") == true),
    "跨页音频去重，失效曲目保留位置");
var songIds = menu.Root.Children.Select(n => n.Id).ToArray();
menu.Root.InvalidateFiles();
await menu.Root.Expand(default);
Check(menu.Root.Children.Select(n => n.Id).SequenceEqual(songIds), "歌单重放时独立计算每页去重与曲目位置");
phaseB.UseMusicSnapshot = true;
var fallbackMenu = await extended.Resolve("am55", default);
Check(fallbackMenu.Root.Walk().Count(n => n.File?.Media == true) == 2
    && fallbackMenu.Root.Note?.Contains("2 首") == true, "旧版分页接口缺失时展示站点当前的真实曲目快照");
phaseB.UseMusicSnapshot = false;

var interactive = await extended.Resolve("BV1xx411c7mD", default);
var branch = interactive.Root.Children.Single(n => n.Title == "秘密通道");
Check(branch.HasMore && interactive.Root.Children.Any(n => n.Note?.Contains("条件") == true)
    && interactive.Root.Children.All(n => n.Title != "隐藏"), "互动分支按需加载并保留限制");
await branch.Expand(default);
var path = branch.Children.Single(n => n.Label == "路径");
var pathMedia = path.Walk().Where(n => n.File?.Media == true).Select(n => n.File!).ToArray();
var selectedPath = new Selection(interactive);
selectedPath.Select(interactive.Root.Id);
await selectedPath.ResolveSelected(default);
Check(branch.Walk().Single(n => n.Title == "返回起点").HasMore, "选择整个目录时只自动加载已经进入的互动路径");
selectedPath.Select(path.Id);
var firstClip = interactive.Root.Walk().First(n => n.File?.Media == true).File!;
Check(pathMedia.Length == 2 && pathMedia[0].Key == firstClip.Key
    && selectedPath.Plan(dir).Count(output => output.Node.File!.Media) == 2
    && branch.Walk().Single(n => n.Title == "循环").Note?.Contains("循环") == true
    && branch.Walk().Single(n => n.Title == "返回起点").HasMore,
    "路径按顺序交付，汇合片段使用同一引用，循环停止递归");
var manifestFile = path.Children.Single(n => n.File?.TypeId == "interactive-path").File!;
Check((await extended.Preview(manifestFile, new(), default))?.Text?.Contains("[301,302]") == true,
    "互动路径顺序独立预览");
phaseB.GraphVersion = 2;
Check((await extended.Inspect(pathMedia[1], pathMedia[1].Profile!.Defaults, default)).Access == Access.Denied,
    "图版本变化阻止旧任务继续");

var replay = await extended.Resolve("https://live.bilibili.com/record/Rtest", default);
var replayFile = replay.Root.Children.Single(n => n.File?.Media == true).File!;
var replayOptions = replayFile.Profile!.Defaults;
phaseB.Playlists["/vod/main.m3u8"] = "#EXTM3U\n#EXT-X-TARGETDURATION:3\n#EXTINF:3,\nmedia.ts\n";
Check((await extended.Inspect(replayFile, replayOptions, default)).Message.Contains("尚未结束"),
    "活动 HLS 不能作为点播下载");
phaseB.Playlists["/vod/main.m3u8"] =
    "#EXTM3U\n#EXT-X-TARGETDURATION:3\n#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"key\"\n#EXTINF:3,\nmedia.ts\n#EXT-X-ENDLIST\n";
Check((await extended.Inspect(replayFile, replayOptions, default)).Message.Contains("DRM"),
    "HLS DRM 单独提示");
phaseB.Playlists["/vod/main.m3u8"] =
    "#EXTM3U\n#EXT-X-TARGETDURATION:3\n#EXTINF:3,\n#EXT-X-BYTERANGE:8\nmedia.ts\n#EXT-X-ENDLIST\n";
Check((await extended.Inspect(replayFile, replayOptions, default)).Message.Contains("字节范围"),
    "缺少同资源前序范围的 HLS 清单被拒绝");
var sliceInput = "https://live.bilibili.com/web-cut/quick-publish.html?live_key=100&start_time=10000&end_time=10020&anchor_id=10";
try
{
    await extended.Resolve(sliceInput, default);
    throw new Exception("匿名用户不应访问授权回放");
}
catch (LoginRequired) { }
if (OperatingSystem.IsWindows())
{
    var fixtureSession = new LocalData(Path.Combine(dir, "phase-b-account"));
    File.WriteAllBytes(fixtureSession.Location("bili.session"),
        ProtectedData.Protect(Encoding.UTF8.GetBytes("SESSDATA=offline"), null, DataProtectionScope.CurrentUser));
    var ignored = new BiliAuth(extendedApi, fixtureSession);
    var slices = await extended.Resolve(sliceInput, default);
    Check(slices.Root.Walk().Count(n => n.File?.Media == true) == 1
        && slices.Root.Children.Any(n => n.Note?.Contains("不可点播") == true),
        "登录后逐段解析回放，重叠受限时段不生成任务");
    var privateCatalog = await extended.Resolve("https://link.bilibili.com/p/center/index#/user-center/my-record", default);
    var privateSession = new Selection(privateCatalog);
    Check(privateCatalog.Root.HasMore && privateCatalog.Root.Children.Single().RefreshOnIdentityChange
        && slices.Root.RefreshOnIdentityChange, "回放目录、场次与深链都声明账号依赖");
    phaseB.ReplayOwner = "乙";
    await privateSession.RefreshIdentity("bili", default);
    Check(privateSession.Nodes.Count() == 1 && !privateSession.Plan(dir).Any(), "换号后不展示旧账号未选中的回放");
    await privateSession.Expand(privateCatalog.Root, default);
    await privateSession.Expand(privateCatalog.Root, default);
    Check(privateCatalog.Root.Children.Select(n => n.Title).SequenceEqual(["乙1", "乙2"]),
        "新账号从第一页重建回放游标与去重集合");
}
Check(phaseB.PrivateRequests <= 1 && !phaseB.CookieOnAssets, "权限接口与媒体请求凭据范围");

var toolDir = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Shiliu", "tools", "8.1.2");
if (MediaTools.HasPair(toolDir))
{
    restored.Data.MediaToolDirectory = toolDir;
    using var mediaTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var ct = mediaTimeout.Token;
    var session = await new MediaTools(local, restored.Preferences).Ensure(new Progress<Transfer>(), ct);
    string Work(string name) => Path.Combine(dir, name);
    async Task Encode(params string[] arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(toolDir, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"))
        {
            UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(arguments[^1])!,
        };
        foreach (var argument in new[] { "-v", "error", "-y" }.Concat(arguments))
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync(ct);
        try { await process.WaitForExitAsync(ct); }
        finally { if (!process.HasExited) process.Kill(true); }
        if (process.ExitCode != 0)
            throw new InvalidOperationException(await error);
    }
    string[] videoInput = ["-f", "lavfi", "-i", "color=black:size=320x180:rate=24"];
    string[] audioInput = ["-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000"];
    await Encode([.. videoInput, "-t", "3", "-c:v", "libx264", Work("video.mp4")]);
    await Encode([.. audioInput, "-t", "3", "-c:a", "aac", Work("sound.m4a")]);
    try
    {
        await session.Validate(Work("sound.m4a"), Work("verified.m4a"), new(Mode: MediaMode.Audio), 3,
            new(new("m4a", "mp4"), AudioCodec: "alac"), ct);
        throw new Exception("后缀不能覆盖来源声明的 ALAC 编码");
    }
    catch (InvalidDataException) { }
    await Encode([.. audioInput, "-t", "3", "-c:a", "alac", Work("lossless.m4a")]);
    await session.Validate(Work("lossless.m4a"), Work("verified.m4a"), new(Mode: MediaMode.Audio), 3,
        new(new("m4a", "mp4"), AudioCodec: "alac"), ct);
    Console.WriteLine("PASS 同一 M4A 容器按声明校验 AAC 与 ALAC");
    var broadcast = new MediaProfile([new(MediaMode.Audio, Containers: [
        new("m4a", "M4A", "m4a"), new("mka", "Matroska", "mka")])]);
    var radio = broadcast.Effective(new(MediaMode.Audio, Audio: "AAC", Container: "mka"));
    var radioPath = Work("broadcast." + broadcast.Choice(radio)!.Extension);
    await session.Mux([Work("sound.m4a")], false, radioPath, radio, 3, ct,
        new(new("mka", "matroska"), AudioCodec: "aac"), new());
    Check(File.Exists(radioPath), "AAC 从 M4A 无损封装到 MKA，FFprobe 独立核对容器与编码");
    var book = new MediaProfile([new(MediaMode.Audio, CanEmbedChapters: true)]);
    var narration = book.Effective(new(MediaMode.Audio, EmbedChapters: true));
    await session.Mux([Work("sound.m4a")], false, Work("book.m4a"), narration, 3, ct,
        new(new("m4a", "mp4"), AudioCodec: "aac", Chapters: 2), new(),
        [new(0, 1000, "引言"), new(1000, 3000, "正文")]);
    Check(narration.EmbedChapters && File.Exists(Work("book.m4a")), "有声书纯音频写入两章并通过 FFprobe 校验");
    // 独立录音来源选择 WAV，无需把 WAV 加到共享工具或 B 站的格式列表中。
    await Encode([.. audioInput, "-t", "3", "-c:a", "pcm_s16le", Work("recording.wav")]);
    var wave = new MediaExpectation(new("wav", "wav"), AudioCodec: "pcm_s16le");
    await session.Validate(Work("recording.wav"), Work("verified.wav"), new(Mode: MediaMode.Audio), 3, wave, ct);
    try
    {
        await session.Validate(Work("sound.m4a"), Work("fake.wav"), new(Mode: MediaMode.Audio), 3,
            wave with { AudioCodec = "" }, ct);
        throw new Exception("不应接受伪装的 WAV");
    }
    catch (InvalidDataException) { }
    Console.WriteLine("PASS 来源声明 WAV 校验规则，拒绝伪装的 M4A");
    var expected = new MediaExpectation(new("mp4", "mp4"), "h264", "aac", 320, 180, 24);
    var a = new MediaOptions(Container: "MP4", FrameRate: 24);
    await session.Mux([Work("video.mp4"), Work("sound.m4a")], false, Work("out.mp4"), a, 3, ct,
        expected with { Chapters = 1 }, new(Audio: new(1)), [new(0, 3000, "章节#一")]);
    Check(File.Exists(Work("out.mp4")), "FFmpeg DASH 原流合并与章节写入、FFprobe 核验");

    await Encode(["-i", Work("lossless.m4a"), "-i", Work("sound.m4a"), "-map", "0:a", "-map", "1:a",
        "-c", "copy", Work("dual.m4a")]);
    await session.Mux([Work("dual.m4a"), Work("video.mp4")], false, Work("lecture.mp4"), a, 3, ct,
        expected, new(Video: new(1), Audio: new(0, 1)));
    Check(File.Exists(Work("lecture.mp4")), "讲座按映射使用第二个输入的视频与第一个输入的第二条音轨");

    await Encode(["-f", "lavfi", "-i", "color=black:size=180x320:rate=24", "-t", "1",
        "-c:v", "libx264", Work("portrait.mp4")]);
    var portrait = new MediaExpectation(new("mp4", "mp4"), "h264", Width: 180, Height: 320);
    var videoOnly = new MediaOptions(Mode: MediaMode.Video, QualityLimit: 100);
    await session.Validate(Work("portrait.mp4"), Work("portrait.mp4"), videoOnly, 1, portrait, ct);
    await session.Validate(Work("portrait.mp4"), Work("portrait.mp4"), videoOnly, 1,
        portrait with { MaxShortEdge = 180 }, ct);
    try
    {
        await session.Validate(Work("portrait.mp4"), Work("portrait.mp4"), videoOnly, 1,
            portrait with { MaxShortEdge = 179 }, ct);
        throw new Exception("未落实来源声明的短边上限");
    }
    catch (InvalidDataException) { }
    Console.WriteLine("PASS 仅按来源声明校验短边，不解释用户画质档位");

    phaseB.Assets["/song.m4a"] = await File.ReadAllBytesAsync(Work("sound.m4a"), ct);
    phaseB.RedirectMusic = true;
    var musicWork = Directory.CreateDirectory(Work("music")).FullName;
    await extended.Download(new(songFile.Reference, Path.Combine(musicWork, "verified.m4a"), songOptions), musicWork, false,
        new Progress<Transfer>(), ct);
    Check(File.Exists(Path.Combine(musicWork, "verified.m4a")) && phaseB.UsedMediaRedirect,
        "原生音频下载、可信 CDN 重定向和 FFprobe 核验");
    await Encode([.. audioInput, "-t", "3", "-c:a", "libmp3lame", Work("sound.mp3")]);
    await session.Validate(Work("sound.mp3"), Work("verified.mp3"), new(Mode: MediaMode.Audio), 3,
        new(new("mp3", "mp3"), AudioCodec: "mp3"), ct);
    Check(File.Exists(Work("sound.mp3")), "MP3 原音轨通过通用成品校验");

    await Encode([.. videoInput, .. audioInput, "-t", "3", "-c:v", "libx264", "-g", "24", "-c:a", "aac",
        "-f", "hls", "-hls_time", "1", "-hls_playlist_type", "vod", Work("source-ts.m3u8")]);
    var ts = File.ReadLines(Work("source-ts.m3u8")).Where(line => line.EndsWith(".ts"))
        .Select(line => File.ReadAllBytes(Work(line))).ToArray();
    var tsManifest = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:4\n#EXT-X-TARGETDURATION:1\n#EXT-X-MEDIA-SEQUENCE:50\n");
    for (var i = 0; i < ts.Length; i++)
    {
        if (i == 1)
            tsManifest.AppendLine("#EXT-X-DISCONTINUITY");
        tsManifest.AppendLine("#EXTINF:1,").AppendLine($"#EXT-X-BYTERANGE:{ts[i].Length}" + (i == 0 ? "@0" : ""))
            .AppendLine("joined.ts");
    }
    phaseB.Assets["/vod/joined.ts"] = ts.SelectMany(segment => segment).ToArray();
    phaseB.Playlists["/vod/main.m3u8"] = tsManifest.AppendLine("#EXT-X-ENDLIST").ToString();
    // 直播滑动窗口评估。连续、重叠及断档窗口都不能作为已结束回放进入点播。
    var closedPlaylist = phaseB.Playlists["/vod/main.m3u8"];
    foreach (var start in new[] { 50, 51, 55 })
    {
        phaseB.Playlists["/vod/main.m3u8"] = $"#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-MEDIA-SEQUENCE:{start}\n"
            + $"#EXTINF:1,\n{start}.ts\n#EXTINF:1,\n{start + 1}.ts\n";
        var active = await extended.Inspect(replayFile, replayOptions, ct);
        Check(active.Access == Access.Denied && active.Message.Contains("尚未结束"), $"活动滑动窗口 {start} 不发布成品");
    }
    phaseB.Playlists["/vod/main.m3u8"] = closedPlaylist;
    var hlsWork = Directory.CreateDirectory(Work("hls")).FullName;
    var replayOutput = new Output(replayFile.Reference, Path.Combine(hlsWork, "verified.mp4"), replayOptions);
    await extended.Download(replayOutput, hlsWork, false, new Progress<Transfer>(), ct);
    Check(File.Exists(replayOutput.Path) && phaseB.FullAssetReads == ts.Length + 1,
        "真实 TS 清单的连续字节范围、时间线断点、无损封装与成品校验");
    var reads = phaseB.FullAssetReads;
    await extended.Download(replayOutput, hlsWork, false, new Progress<Transfer>(), ct);
    Check(phaseB.FullAssetReads == reads && phaseB.ProbeReads >= ts.Length,
        "HLS 重新读取清单及版本探针后复用完整分片");
    phaseB.AssetVersion = "v2";
    await extended.Download(replayOutput, hlsWork, false, new Progress<Transfer>(), ct);
    Check(phaseB.FullAssetReads == reads + ts.Length, "同长度 HLS 分片版本改变会重取");
    phaseB.ExpireRangeOnce = true;
    phaseB.TruncateRangeOnce = true;
    var retryWork = Directory.CreateDirectory(Work("hls-retry")).FullName;
    List<string> hlsStages = [];
    await extended.Download(replayOutput with { Path = Path.Combine(retryWork, "verified.mp4") }, retryWork,
        false, new DownloadProgress(update => hlsStages.Add(update.Stage)), ct);
    Check(hlsStages.Contains("正在刷新下载地址") && phaseB.ResumedRange,
        "HLS 地址过期刷新，分片短读后按强 ETag 与字节范围续传");

    foreach (var (label, input, codec) in new[] { ("picture", videoInput, new[] { "-c:v", "libx264", "-g", "24" }),
        ("sound", audioInput, new[] { "-c:a", "aac" }) })
    {
        var origin = Directory.CreateDirectory(Work("source-" + label)).FullName;
        await Encode([.. input, "-t", "3", .. codec, "-f", "hls", "-hls_time", "1", "-hls_segment_type",
            "fmp4", "-hls_playlist_type", "vod", Path.Combine(origin, "source.m3u8")]);
        phaseB.Playlists[$"/vod/{label}/source.m3u8"] = File.ReadAllText(Path.Combine(origin, "source.m3u8"));
        foreach (var piece in Directory.GetFiles(origin).Where(file => !file.EndsWith(".m3u8")))
            phaseB.Assets[$"/vod/{label}/{Path.GetFileName(piece)}"] = File.ReadAllBytes(piece);
    }
    phaseB.Playlists["/vod/main.m3u8"] = """
        #EXTM3U
        #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio",NAME="普通话",DEFAULT=YES,URI="sound/source.m3u8"
        #EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=320x180,FRAME-RATE=24,CODECS="avc1.640015,mp4a.40.2",AUDIO="audio"
        picture/source.m3u8
        """;
    var multiTrack = await extended.Inspect(replayFile, replayOptions, ct);
    var explicitHls = new Options(Media: replayOptions.Media! with { QualityLimit = 180, Codec = "AVC", AudioTrack = "audio:普通话", FrameRate = 24 });
    var separateWork = Directory.CreateDirectory(Work("separate")).FullName;
    var separate = Path.Combine(separateWork, "verified.mp4");
    await extended.Download(new(replayFile.Reference, separate, explicitHls), separateWork, false, new Progress<Transfer>(), ct);
    Check(multiTrack.Media!.AudioTracks?.Single().Id == "audio:普通话" && File.Exists(separate),
        "真实 fMP4 初始化段、独立音轨、规格选择、封装与 FFprobe 核验");
    Check(!phaseB.CookieOnAssets, "登录不会将凭据写入媒体及清单请求");
    await session.Validate(Work("out.mp4"), Work("direct.mp4"), a, 3, expected, ct);
    handler.DirectMedia = await File.ReadAllBytesAsync(Work("out.mp4"), ct);
    var downloaded = Work("bilibili-direct.mp4");
    var stages = new List<string>();
    var liveSite = new BiliSite(api, new BiliCatalog(api), transfer, new MediaTools(local, restored.Preferences));
    await liveSite.Download(new(media.Reference, downloaded, new(Media: a with { FrameRate = 0 })), dir, false,
        new DownloadProgress(update => stages.Add(update.Stage)), ct);
    Check(stages.Contains("正在刷新下载地址") && !stages.Contains("正在合并媒体")
        && handler.UsedBackup && File.ReadAllBytes(downloaded).SequenceEqual(handler.DirectMedia),
        "失效地址刷新、主备 CDN 切换和完整 MP4 直接保存");
    handler.DirectMedia = null;
    for (var i = 1; i <= 2; i++)
        await Encode([.. videoInput, .. audioInput, "-t", "3", "-c:v", "libx264", "-c:a", "aac", Work($"segment{i}.flv")]);
    await session.Mux([Work("segment1.flv"), Work("segment2.flv")], true, Work("concat.mkv"),
        new(Container: "MKV"), 6, ct, expected with { Container = new("mkv", "matroska"), FrameRate = 0 }, new());
    Check(File.Exists(Work("concat.mkv")), "真实 FLV 有序分段无损封装");
    try
    {
        await session.Validate(Work("out.mp4"), Work("fake.mkv"), a, 3, expected, ct);
        throw new Exception("不应接受错误容器");
    }
    catch (InvalidDataException) { }
    try
    {
        await session.Validate(Work("out.mp4"), Work("direct.mp4"), a, 999, expected, ct);
        throw new Exception("不应接受错误时长");
    }
    catch (InvalidDataException) { }
    Check(File.Exists(Work("video.mp4")) && File.Exists(Work("sound.m4a")), "错误成品被拒并保留输入");
    if (int.TryParse(Environment.GetEnvironmentVariable("SHILIU_BATCH_MINUTES"), out var minutes))
    {
        var duration = TimeSpan.FromMinutes(minutes);
        var batch = Directory.CreateDirectory(Work("batch")).FullName;
        var clock = Stopwatch.StartNew();
        var process = Process.GetCurrentProcess();
        var batchLocal = new LocalData(batch);
        var batchState = new Workspace(new WorkspaceFile(batchLocal), new OutputStorage());
        batchState.Data.Parallel = 1;
        var batchSites = new Sites([extended], []);
        var batchQueue = new DownloadQueue(batchSites, batchState, new TemporaryCleanup(batchState, new TemporaryDirectory()));
        phaseB.Assets["/lesson.mp4"] = File.ReadAllBytes(Work("out.mp4"));
        phaseB.Assets["/video.mp4"] = File.ReadAllBytes(Work("video.mp4"));
        phaseB.Assets["/sound.m4a"] = File.ReadAllBytes(Work("sound.m4a"));
        var startedHandles = process.HandleCount;
        var peakHandles = startedHandles;
        var countFiles = 0;
        long maxWork = 0, maxTemporary = 0;
        do
        {
            if (countFiles == 50)
            {
                phaseB.Playlists["/vod/main.m3u8"] = closedPlaylist;
                phaseB.TruncateRangeOnce = true;
                phaseB.ResumedRange = false;
            }
            if (countFiles == 100)
                phaseB.LimitLyricOnce = true;
            if (countFiles == 200)
            {
                var unavailable = Directory.CreateDirectory(batchLocal.Location("workspace.json.new"));
                batchQueue.Save();
                Check(batchQueue.StorageError != null, "批量队列遇到状态写入失败时显示错误");
                unavailable.Delete();
                batchQueue.Save();
                Check(batchQueue.StorageError == null, "解除写入阻塞后可恢复保存");
            }
            if (countFiles == 250)
            {
                batchQueue.Shutdown();
                batchState = new Workspace(new WorkspaceFile(batchLocal), new OutputStorage());
                batchQueue = new DownloadQueue(batchSites, batchState, new TemporaryCleanup(batchState, new TemporaryDirectory()));
                Check(batchQueue.Jobs.Sum(job => job.Files.Count(file => file.Done)) == 250,
                    "批量队列重载后归档与成品一致");
            }
            phaseB.BatchDash = countFiles % 10 == 0;
            var files = new List<Entry>();
            foreach (var (fileRef, options, ext) in new[]
            {
                (courseFile.Reference, courseFile.Profile!.Defaults, "mp4"),
                (songFile.Reference, songOptions, "m4a"),
                (lyrics.Reference, new Options(), "lrc"),
                (replayFile.Reference, replayOptions, "mp4"),
                (courseFile.Reference, courseFile.Profile.Defaults, "mp4")
            })
                files.Add(new Entry(new(fileRef, Path.Combine(batch, $"{countFiles + files.Count}.{ext}"), options)));
            var group = new Job { Title = "批量稳定性", Site = course.Site, Source = course.Source, Files = files, Directory = batch };
            batchState.Data.Jobs.Add(group);
            foreach (var entry in files)
            {
                var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Notify()
                {
                    if (batchQueue.Idle && entry.State != Status.Waiting)
                        idle.TrySetResult();
                }
                batchQueue.Changed += Notify;
                batchQueue.Pump();
                var groupIdle = idle.Task.WaitAsync(TimeSpan.FromSeconds(30));
                var privateFolder = Path.Combine(batch, ".shiliu-" + entry.Id.ToString("N"));
                while (!groupIdle.IsCompleted)
                {
                    await Task.WhenAny(groupIdle, Task.Delay(20));
                    try
                    {
                        if (Directory.Exists(privateFolder))
                            maxTemporary = Math.Max(maxTemporary, Directory.EnumerateFiles(privateFolder, "*",
                                SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length));
                    }
                    catch (IOException) { } // 发布与清理可能在枚举期间移走文件。
                }
                await groupIdle;
                batchQueue.Changed -= Notify;
                if (entry.State != Status.Completed || new FileInfo(entry.Output.Path).Length != entry.Length)
                    throw new Exception(entry.Error + " " + entry.Output.Path);
                countFiles++;
                process.Refresh();
                peakHandles = Math.Max(peakHandles, process.HandleCount);
                maxWork = Math.Max(maxWork, process.WorkingSet64);
                var delay = duration * (Math.Min(countFiles, 500) / 500d) - clock.Elapsed;
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay);
            }
            if (countFiles % 50 == 0)
                Console.WriteLine($"Batch {countFiles}, {clock.Elapsed}");
        } while (countFiles < 500 || clock.Elapsed < duration);
        process.Refresh();
        Check(!phaseB.LimitLyricOnce && !phaseB.TruncateRangeOnce && phaseB.ResumedRange,
            "批量任务完成限流重试与 HLS 断流续传");
        Check(!Directory.EnumerateDirectories(batch, ".shiliu-*").Any()
            && batchQueue.Jobs.Count == countFiles / 5 && batchState.Data.PendingCleanup.Count == 0
            && batchQueue.Jobs.All(j => j.Finished != null)
            && batchQueue.Jobs.SelectMany(j => j.Files).Select(e => e.Output.Path).Distinct().Count() == countFiles,
            $"批量 {countFiles} 文件 {clock.Elapsed}，句柄 {startedHandles}/{peakHandles}/{process.HandleCount}，工作集采样峰值 {maxWork}，暂存采样峰值 {maxTemporary}");
    }
}
else
    Console.WriteLine("SKIP 实际媒体工具不可用，可通过 SHILIU_FFMPEG_DIR 指定。");
Directory.Delete(dir, true);

sealed class ExtendedResponses : HttpMessageHandler
{
    private static string Fixture([CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "fixtures", "bilibili", "phase-b.json");
    private static readonly JsonNode Phase = JsonNode.Parse(File.ReadAllText(Fixture()))!;
    public readonly Dictionary<string, byte[]> Assets = [];
    public readonly Dictionary<string, string> Playlists = [];
    public long GraphVersion = 1;
    public bool FullInsteadOfPreview, BatchDash;
    public bool UseMusicSnapshot;
    public bool CookieOnAssets;
    public int FullAssetReads;
    public int ProbeReads;
    public int PrivateRequests;
    public string ReplayOwner = "甲";
    public bool ExpireRangeOnce, LimitLyricOnce;
    public bool TruncateRangeOnce;
    public bool ResumedRange;
    public bool RedirectMusic;
    public bool UsedMediaRedirect;
    public string AssetVersion = "v1";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var u = request.RequestUri!;
        var path = u.AbsolutePath;
        var query = System.Web.HttpUtility.ParseQueryString(u.Query);
        if (u.Host is "fixtures.bilivideo.com" or "fixtures.hdslb.com")
            CookieOnAssets |= request.Headers.Contains("Cookie");
        if (Playlists.TryGetValue(path, out var hls))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(hls) });
        if (path == "/lrc/demo.lrc" && LimitLyricOnce)
        {
            LimitLyricOnce = false;
            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new(TimeSpan.FromSeconds(1));
            return Task.FromResult(limited);
        }
        if (path == "/lrc/demo.lrc")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[00:00.00]示例歌词") });
        if (path == "/song.m4a" && RedirectMusic)
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
            redirect.Headers.Location = new Uri("https://fixtures.hdslb.com/verified-song.m4a");
            return Task.FromResult(redirect);
        }
        if (path == "/verified-song.m4a")
        {
            UsedMediaRedirect = u.Host == "fixtures.hdslb.com" && request.Headers.Range != null;
            path = "/song.m4a";
        }
        if (Assets.TryGetValue(path, out var bytes))
        {
            if (path == "/vod/joined.ts" && request.Headers.Range!.Ranges.Single().From == 0 && ExpireRangeOnce)
            {
                ExpireRangeOnce = false;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }
            var range = request.Headers.Range!.Ranges.Single();
            var start = (int)(range.From ?? 0);
            var end = (int)(range.To ?? bytes.Length - 1);
            if (start == end)
                Interlocked.Increment(ref ProbeReads);
            else
                Interlocked.Increment(ref FullAssetReads);
            var responseEnd = end;
            if (path == "/vod/joined.ts" && start == 0 && end > 4 && TruncateRangeOnce)
            {
                responseEnd = end / 2;
                TruncateRangeOnce = false;
            }
            if (path == "/vod/joined.ts" && request.Headers.IfRange?.EntityTag?.Tag == "\"" + AssetVersion + "\"")
                ResumedRange |= start > 0 && start < end;
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(bytes[start..(responseEnd + 1)]),
            };
            response.Content.Headers.ContentLength = end - start + 1;
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, bytes.Length);
            response.Headers.ETag = new EntityTagHeaderValue("\"" + AssetVersion + "\"");
            return Task.FromResult(response);
        }
        if (UseMusicSnapshot && path == "/audio/music-service-c/web/song/of-menu")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        var data = path switch
        {
            "/pugv/view/web/season/v2" => FixtureData("course"),
            "/pgc/view/web/season" => """{"season_id":40,"title":"番剧","episodes":[{"id":730,"aid":1,"cid":1,"title":"片段"}]}""",
            "/pugv/player/web/playurl" when query["ep_id"] == "731" => null,
            "/pugv/player/web/playurl" when BatchDash => """
                {"timelength":3000,"dash":{"video":[{"id":16,"codecs":"avc1","width":320,"height":180,
                "baseUrl":"https://fixtures.bilivideo.com/video.mp4"}],
                "audio":[{"id":30280,"codecs":"mp4a","baseUrl":"https://fixtures.bilivideo.com/sound.m4a"}]}}
                """,
            "/pugv/player/web/playurl" => $$"""
                {"timelength":3000,"is_preview":{{(query["ep_id"] == "732" && !FullInsteadOfPreview ? 1 : 0)}},
                  "quality":16,"durl":[{"order":1,"size":{{Assets.GetValueOrDefault("/lesson.mp4")?.Length ?? 6}},"length":3000,"url":"https://fixtures.bilivideo.com/lesson.mp4"}]}
                """,
            "/x/web-interface/nav" => """{"wbi_img":{"img_url":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.png","sub_url":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.png"}}""",
            "/x/web-interface/view" => FixtureData("interactive"),
            "/x/player/wbi/v2" => JsonSerializer.Serialize(new { interaction = new { graph_version = GraphVersion } }),
            "/x/stein/edgeinfo_v2" => FixtureData(query["edge_id"] == "0" ? "start" : "edge"),
            "/audio/music-service-c/web/song/info" when u.Host == "www.bilibili.com" => FixtureData("music"),
            "/audio/music-service-c/web/menu/info" => FixtureData("menu"),
            "/audio/music-service-c/menus/55" when u.Host == "api.bilibili.com" =>
                """{"songsList":[{"id":101,"title":"第一首","duration":3},{"id":102,"title":"第二首"}]}""",
            "/audio/music-service-c/web/song/of-menu" => FixtureData(query["pn"] == "1" ? "musicFirst" : "musicNext"),
            "/audio/music-service-c/web/url" =>
                $$"""{"type":1,"size":{{Assets.GetValueOrDefault("/song.m4a")?.Length ?? 60000}},"cdns":["https://fixtures.bilivideo.com/song.m4a"]}""",
            "/xlive/web-room/v1/index/getInfoByRoom" => """{"room_info":{"live_status":1}}""",
            "/xlive/web-room/v1/record/getInfoByLiveRecord" => FixtureData("replay"),
            "/xlive/app-blink/v1/anchorVideo/AnchorGetReplayList" when request.Headers.Contains("Cookie") =>
                JsonSerializer.Serialize(new
                {
                    pagination = new { total = 21 },
                    replay_info = new[] { new { replay_id = int.Parse(query["page"]!), live_key = 100,
                        start_time = 10000, end_time = 10020, live_info = new { title = ReplayOwner + query["page"] } } },
                }),
            "/xlive/web-room/v1/videoService/GetUserSliceStream" when query["live_uid"] == "10"
                && u.Host == "api.live.bilibili.com" && request.Headers.Contains("Cookie") => Private(),
            _ => throw new InvalidOperationException("Unexpected fixture request " + path),
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(data == null ? """{"code":-10403,"message":"需要购买课程"}"""
                : "{\"code\":0,\"data\":" + data + "}")
        });
    }

    private string Private()
    {
        PrivateRequests++;
        return FixtureData("slices");
    }

    private static string FixtureData(string name) => Phase[name]!.ToJsonString();
}

sealed class DownloadProgress(Action<Transfer> report) : IProgress<Transfer>
{
    public void Report(Transfer value) => report(value);
}

sealed class LoginUpdates(Action<LoginStep> report) : IProgress<LoginStep>
{
    public void Report(LoginStep value) => report(value);
}

/// <summary>模拟站点访问状态，覆盖真实认证实现的二维码、账号验证和本地会话读写。</summary>
sealed class AuthorizationResponses : HttpMessageHandler
{
    public bool Busy;
    public bool Expired;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        if (path.EndsWith("/generate"))
            response.Content = new StringContent("""{"data":{"url":"https://passport.bilibili.com/fixture","qrcode_key":"local-test"}}""");
        else if (path.EndsWith("/poll"))
        {
            response.Headers.TryAddWithoutValidation("Set-Cookie", "SESSDATA=fixture; Path=/; HttpOnly");
            response.Content = new StringContent("""{"data":{"code":0}}""");
        }
        else if (path == "/x/web-interface/nav")
        {
            if (Busy)
                response.StatusCode = HttpStatusCode.ServiceUnavailable;
            else
                response.Content = new StringContent(Expired || !request.Headers.Contains("Cookie")
                    ? """{"code":-101}""" : """{"code":0,"data":{"isLogin":true,"uname":"测试账号"}}""");
        }
        else
            throw new InvalidOperationException(path);
        return Task.FromResult(response);
    }
}

sealed class TestSite : ISite
{
    public int MainCount;
    private bool first = true;
    public string Id => "test";
    public string Name => "Test";

    public bool Matches(string input) => false;

    public Task<Catalog> Resolve(string input, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<Availability> Inspect(Resource f, Options o, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task Download(
        Output o,
        string work,
        bool restart,
        IProgress<Transfer> progress,
        CancellationToken ct
    )
    {
        if (o.File.Key == "bad" && first)
        {
            first = false;
            throw new IOException("模拟失败");
        }
        if (o.File.Key == "a")
            MainCount++;
        return File.WriteAllTextAsync(o.Path, "ok", ct);
    }
}

sealed class Responses : HttpMessageHandler
{
    private static string Fixture([CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "fixtures", "bilibili", "phase-a.json");
    private static readonly JsonNode phase = JsonNode.Parse(File.ReadAllText(Fixture()))!;
    public string Mode = "valid";
    public int Transfers;
    public long Offset;
    public bool Preview;
    public bool Block;
    public bool PhaseA;
    public int Requests;
    public byte[]? DirectMedia;
    private int playRequests;
    public bool UsedBackup;
    public bool CollectionLogin, NewCollection;
    public int ServiceError;
    public string? PlayOverride;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken ct
    )
    {
        Requests++;
        if (Block)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PreconditionFailed));
        if (request.RequestUri!.Host == "b23.tv")
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
            redirect.Headers.Location = new Uri("https://m.bilibili.com/video/BV1xx411c7mD?p=02");
            return Task.FromResult(redirect);
        }
        if (request.RequestUri.Host == "fixture.hdslb.com")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"body":[{"from":0,"to":1,"content":"示例字幕"}]}"""),
            });
        if (request.RequestUri.Host == "fixture.bilivideo.com" && DirectMedia is { } payload)
        {
            if (request.RequestUri.AbsolutePath != "/backup")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            UsedBackup = true;
            var asset = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(payload),
            };
            asset.Headers.ETag = new EntityTagHeaderValue("\"version-1\"");
            asset.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, payload.Length - 1, payload.Length);
            return Task.FromResult(asset);
        }
        if (request.RequestUri!.Host == "media.example.test")
        {
            Transfers++;
            if (Mode == "transient")
            {
                Mode = "valid";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            Offset = request.Headers.Range!.Ranges.Single().From!.Value;
            var from = Mode == "ignored" ? 0 : (int)Offset;
            var res = new HttpResponseMessage(
                Mode == "ignored" ? HttpStatusCode.OK : HttpStatusCode.PartialContent
            )
            {
                Content = new ByteArrayContent(Encoding.ASCII.GetBytes("0123456789"[from..])),
            };
            res.Headers.ETag = new EntityTagHeaderValue(Mode == "changed" ? "\"two\"" : "\"one\"");
            res.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                Mode == "wrong" ? 0 : from,
                9,
                10
            );
            return Task.FromResult(res);
        }
        const string collectionPath = "/x/polymer/web-space/seasons_archives_list";
        if (CollectionLogin && request.RequestUri.AbsolutePath == collectionPath
            && request.RequestUri.Query.Contains("page_num=2"))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("""{"code":-101}""") });
        string data = request.RequestUri.AbsolutePath switch
        {
            collectionPath when NewCollection && request.RequestUri.Query.Contains("page_num=1") =>
                """{"archives":[{"aid":4,"title":"新首页"}],"page":{"page_num":1,"page_size":2,"total":3}}""",
            collectionPath => phase[
                request.RequestUri.Query.Contains("page_num=2") ? "collectionNext" : "collectionFirst"]!.ToJsonString(),
            "/x/series/archives" => phase["series"]!.ToJsonString(),
            "/x/web-interface/view" => """
                {"aid":1,"bvid":"BV1xx411c7mD","title":"教程","pages":[
                  {"cid":11,"part":"第一节","page":1},{"cid":12,"part":"第二节","page":2}],
                  "ugc_season":{"title":"系列","sections":[{"episodes":[{"aid":1},{"aid":2,"title":"另一条视频"}]}]}}
                """,
            "/x/web-interface/nav" =>
                """{"wbi_img":{"img_url":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.png","sub_url":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.png"}}""",
            "/pgc/review/user" => """{"media":{"season_id":10}}""",
            "/pgc/view/web/season" when request.RequestUri.Query == "?ep_id=98" => phase["season"]!.ToJsonString(),
            "/pgc/view/web/season" =>
                """{"season_id":10,"episodes":[{"id":81,"cid":99,"aid":1,"title":"第一集"},{"id":82,"cid":100,"aid":1,"title":"第二集"}]}""",
            "/x/player/wbi/playurl" when PlayOverride != null => PlayOverride,
            "/x/player/wbi/playurl" when DirectMedia != null => new JsonObject
            {
                ["video_codecid"] = 7, ["timelength"] = 3000,
                ["durl"] = new JsonArray(new JsonObject
                {
                    ["order"] = 1, ["length"] = 3000, ["size"] = DirectMedia.Length,
                    ["url"] = "https://fixture.bilivideo.com/expired",
                    ["backup_url"] = ++playRequests > 1 ? new JsonArray("https://fixture.bilivideo.com/backup") : new JsonArray(),
                }),
            }.ToJsonString(),
            "/x/player/wbi/playurl" when PhaseA => phase["dash"]!.ToJsonString(),
            "/x/player/wbi/playurl" => Preview
                ? """{"is_preview":1}"""
                : """
                    {"timelength":2000,"durl":[{"order":1,"size":6,"length":1000,"url":"https://test.bilivideo.com/1"},
                      {"order":2,"size":6,"length":1000,"url":"https://test.bilivideo.com/2"}]}
                    """,
            "/x/player/wbi/v2" => PhaseA ? phase["player"]!.ToJsonString() : "{}",
            "/x/v1/dm/list.so" => "",
            _ => throw new InvalidOperationException(request.RequestUri.AbsolutePath),
        };
        if (request.RequestUri.Query == "?aid=2")
            data = data.Replace("\"aid\":1", "\"aid\":2");
        if (request.RequestUri.AbsolutePath == "/x/player/wbi/playurl" && ServiceError != 0)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { code = ServiceError })),
            });
        return Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri.AbsolutePath == "/x/v1/dm/list.so"
                    ? """<i><d p="1.5,1,25,16711680">你好</d></i>""" : "{\"code\":0,\"data\":" + data + "}"),
            }
        );
    }
}
