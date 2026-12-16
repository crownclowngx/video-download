#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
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
        Load = token =>
            Task.FromResult(
                new List<Node>
                {
                    new("extra", "附件") { File = file with { Key = "b", Extension = "zip" } },
                }
            ),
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
Directory.Delete(dir, true);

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
    public string Mode = "valid";
    public int Transfers;
    public long Offset;
    public bool Preview;
    public bool Block;
    public int Requests;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken ct
    )
    {
        Requests++;
        if (Block)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PreconditionFailed));
        if (request.RequestUri!.Host == "media.example.test")
        {
            Transfers++;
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
            "/x/web-interface/view" => """
                {"aid":1,"bvid":"BV1xx411c7mD","title":"教程","pages":[
                  {"cid":11,"part":"第一节","page":1},{"cid":12,"part":"第二节","page":2}],
                  "ugc_season":{"title":"系列","sections":[{"episodes":[{"aid":1},{"aid":2,"title":"另一条视频"}]}]}}
                """,
            "/x/web-interface/nav" =>
                """{"wbi_img":{"img_url":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.png","sub_url":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.png"}}""",
            "/pgc/review/user" => """{"media":{"season_id":10}}""",
            "/pgc/view/web/season" =>
                """{"season_id":10,"episodes":[{"id":81,"cid":99,"aid":1,"title":"第一集"},{"id":82,"cid":100,"aid":1,"title":"第二集"}]}""",
            "/x/player/wbi/playurl" => Preview
                ? """{"is_preview":1}"""
                : """
                    {"timelength":2000,"durl":[{"order":1,"size":6,"length":1000,"url":"https://test.bilivideo.com/1"},
                      {"order":2,"size":6,"length":1000,"url":"https://test.bilivideo.com/2"}]}
                    """,
            "/x/player/wbi/v2" => "{}",
            _ => throw new InvalidOperationException(request.RequestUri.AbsolutePath),
        };
        if (request.RequestUri.Query == "?aid=2")
            data = data.Replace("\"aid\":1", "\"aid\":2");
        return Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":0,\"data\":" + data + "}"),
            }
        );
    }
}
