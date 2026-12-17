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
var transfer = new BiliTransfer(api, new Bandwidth());
var workspace = new Workspace(local);
var site = new BiliSite(api, new BiliCatalog(api), transfer, new MediaTools(local, workspace));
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
var categorized = await site.Resolve("ep98", default);
Check(categorized.Root.Children.Select(n => n.Title).SequenceEqual(["正片", "特别篇", "附加内容"])
    && new Selection(categorized).Plan(dir).Single().Node.Title == "特别篇"
    && categorized.Root.Children[2].Walk().All(n => n.File == null), "剧集分类、特别篇定位与未发布");
var media = selected.Plan(dir)[0].Output.File;
Check((await site.Inspect(media, new(), default)).Bytes == 12, "多段媒体");
var firstMedia = selected.Plan(dir)[0].Node;
selected.SetBatch(media, new(Container: "MKV"));
selected.Override(firstMedia, new(Mode: MediaMode.Audio, Audio: "FLAC", MaxHeight: 720));
var biliPlan = selected.Plan(dir);
Check(biliPlan[0].Output.Path.EndsWith(".flac") && biliPlan[0].Output.Options.MaxHeight == 0
    && biliPlan.Skip(1).All(p => p.Output.Path.EndsWith(".mkv")), "B 站批量 MKV 与单文件 FLAC");
selected.Override(firstMedia, null);
foreach (var (codec, ext) in new[] { ("", "m4a"), ("AAC", "m4a"), ("E-AC-3", "eac3") })
{
    selected.SetBatch(media, new(MediaMode.Audio, Audio: codec));
    Check(selected.Plan(dir).All(p => p.Output.Path.EndsWith("." + ext)), "B 站音频后缀 " + ext);
}
Check((await site.Inspect(media, new(Container: "unknown"), default)).Access == Access.Denied,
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
var rate = await site.Inspect(media, new(FrameRate: 29.97m), default);
Check(rate.Access == Access.Allowed && rate.Estimated && rate.FrameRates!.Contains(60)
    && rate.AudioTracks!.Length == 2 && rate.AudioBitrates!.Contains(128000), "通用帧率、码率与音轨能力");
var english = rate.AudioTracks!.Single(t => t.Label.StartsWith("en")).Id;
var audioResult = await site.Inspect(media, new(Mode: MediaMode.Audio, AudioTrack: english), default);
Check(audioResult.Access == Access.Allowed && audioResult.Extension == "m4a"
    && audioResult.Bytes == 160000, "按稳定标识选择音轨");
Check((await site.Inspect(media, new(FrameRate: 24), default)).Access == Access.Denied
    && (await site.Inspect(media, new(Audio: "FLAC"), default)).Access == Access.Denied
    && (await site.Inspect(media, new(Container: "MKV", Audio: "FLAC"), default)).Access != Access.Denied,
    "明确帧率与容器组合校验");
Check((await site.Inspect(media, new(Mode: MediaMode.Audio), default)).Extension == "flac",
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
    Check(account.Account == "测试账号" && steps.Any(step => step.Qr?.Length > 0), "扫码确认后验证身份");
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
    Source = "source",
    Directory = dir,
    Files =
    [
        new Entry(new(file, Path.Combine(dir, "main.pdf"), new())) { State = Status.Running },
        new Entry(new(file with { Key = "bad" }, Path.Combine(dir, "extra.pdf"), new()))
        {
            State = Status.Paused,
        },
    ],
};
workspace.Data.Jobs.Add(job);
workspace.Save();
var restored = new Workspace(local);
job = restored.Data.Jobs.Single();
Check(job.Files.All(e => e.State == Status.Paused), "重启后手动暂停和被中断项不自动启动");
var fake = new TestSite();
var queue = new DownloadQueue(new Sites([fake], []), restored, new Bandwidth());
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
        && new Workspace(local).Data.Jobs[0].Finished != null,
    "仅补下失败文件并归档"
);
var published = new Entry(new(file, Path.Combine(dir, "published.pdf"), new())) { State = Status.Paused };
var interrupted = new Job { Title = "已经发布", Source = "source", Directory = dir, Files = [published] };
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
    && new Workspace(local).Data.Jobs.Single(j => j.Id == interrupted.Id).Finished != null,
    "重启恢复已经验证并发布的文件");

var toolDir = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Shiliu", "tools", "8.1.2");
if (MediaTools.HasPair(toolDir))
{
    restored.Data.MediaToolDirectory = toolDir;
    using var mediaTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var ct = mediaTimeout.Token;
    var session = await new MediaTools(local, restored).Ensure(new Progress<Transfer>(), ct);
    string Work(string name) => Path.Combine(dir, name);
    async Task Encode(params string[] arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(toolDir, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"))
        {
            UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true,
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
    var expected = new MediaExpectation("h264", "aac", 320, 180, 24);
    var a = new Options(Container: "MP4", FrameRate: 24);
    await session.Mux([Work("video.mp4"), Work("sound.m4a")], false, Work("out.mp4"), a, 3, ct,
        expected with { Chapters = 1 }, [new(0, 3000, "章节#一")]);
    Check(File.Exists(Work("out.mp4")), "FFmpeg DASH 原流合并与章节写入、FFprobe 核验");
    await session.Validate(Work("out.mp4"), Work("direct.mp4"), a, 3, expected, ct);
    handler.DirectMedia = await File.ReadAllBytesAsync(Work("out.mp4"), ct);
    var downloaded = Work("bilibili-direct.mp4");
    var stages = new List<string>();
    var liveSite = new BiliSite(api, new BiliCatalog(api), transfer, new MediaTools(local, restored));
    await liveSite.Download(new(media, downloaded, a with { FrameRate = 0 }), dir, false,
        new DownloadProgress(update => stages.Add(update.Stage)), ct);
    Check(stages.Contains("正在刷新下载地址") && !stages.Contains("正在合并媒体")
        && handler.UsedBackup && File.ReadAllBytes(downloaded).SequenceEqual(handler.DirectMedia),
        "失效地址刷新、主备 CDN 切换和完整 MP4 直接保存");
    handler.DirectMedia = null;
    for (var i = 1; i <= 2; i++)
        await Encode([.. videoInput, .. audioInput, "-t", "3", "-c:v", "libx264", "-c:a", "aac", Work($"segment{i}.flv")]);
    await session.Mux([Work("segment1.flv"), Work("segment2.flv")], true, Work("concat.mkv"),
        new(Container: "MKV"), 6, ct, expected with { FrameRate = 0 });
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
}
else
    Console.WriteLine("SKIP 实际媒体工具不可用，可通过 SHILIU_FFMPEG_DIR 指定。");
Directory.Delete(dir, true);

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
        string data = request.RequestUri.AbsolutePath switch
        {
            "/x/polymer/web-space/seasons_archives_list" => phase[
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
