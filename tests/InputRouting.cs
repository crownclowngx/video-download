#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using VideoDownload.Core;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Providers.Bilibili;

static void Check(bool condition, string title)
{
    if (!condition) throw new Exception(title);
    Console.WriteLine($"PASS {title}");
}

const string lesson = "https://campus.example/p/42";
const string other = "https://public.example/handout";
var campus = new Documents("campus", s => s == lesson || s == "42",
    s => s.Contains(lesson) ? ["42"] : []);
var partner = new Documents("partner", s => s == lesson || s == "42");
var last = new Documents("public", s => s.StartsWith("https://"), _ => throw new Exception("兜底收到文案"));
var policy = new InputRouting(WebInputs.Candidates, last.Id, partner.Id);
var folder = Directory.CreateTempSubdirectory("shiliu-route-");
try
{
    using var api = new BiliApi();
    var data = new LocalData(folder.FullName);
    var bili = new BiliSite(api, new BiliCatalog(api), new BiliTransfer(api, new Bandwidth(), new OutputStorage()),
        new MediaTools(data, new Workspace(new WorkspaceFile(data), new OutputStorage()).Preferences));
    var inputs = new InputResolver(new Sites([last, bili], [], new(WebInputs.Candidates, last.Id)));
    const string video = "https://www.bilibili.com/video/BV1xx411c7mD?p=2";
    var requests = inputs.Prepare($"BV1xx411c7mD\n{video}\n请看 https://b23.tv/example，{other}");
    Check(requests.Select(x => x.Source.Site).SequenceEqual(["bili", "bili", "bili", "public"])
        && requests[1].Source.Input == video, "R1 自研 B 站编号、分 P 和混合分享短链保持归属");
}
finally { folder.Delete(true); }

foreach (var order in new ISite[][] { [campus, partner, last], [last, partner, campus] })
{
    var sites = new Sites(order, [], policy);
    var inputs = new InputResolver(sites);
    var before = last.Calls;
    Check(sites.Match(lesson) == campus && sites.Match(other) == last, "R1 自研、专属和兜底按角色匹配");
    var requests = inputs.Prepare($"分享 {other}，{lesson} 还有 {other}\n{lesson}");
    Check(requests.Select(r => r.Source).SequenceEqual([
        new SiteInput("public", other), new("campus", "42"), new("campus", lesson)
    ]), "R2 按位置合并，专属局部编号不再二次分派");
    await inputs.Resolve(requests[0], default);
    await inputs.Resolve(requests[1], default);
    Check(last.Calls == before + 1 && last.Last == other && campus.Last == "42", "R2 兜底仅收到一个完整地址");
    foreach (var input in new[] { "文字", "77", @"C:\课件", "file:///tmp/a", "https://u:p@public.example",
        "https://localhost/page", "https://127.0.0.1", "https://[::1]/", "https://10.0.0.1",
        "https://internal.local/", "https://public.example:81/" })
        Check(inputs.Prepare(input).Single().Source.Site == null, "R2 不合规输入留在本地");
    var original = requests[2];
    foreach (var error in new Exception[] { new LoginRequired("登录", "auth"), new UnauthorizedAccessException(),
        new TimeoutException(), new InvalidDataException("无合适资源") })
    {
        campus.Error = error;
        var failure = (InputFailure)await inputs.Resolve(original, default);
        Check(failure.Request == original && failure.LoginSite == (error is LoginRequired ? "auth" : null),
            "R3 失败保留原请求并按当前结果更新授权方");
    }
    campus.Error = null;
    using var stop = new CancellationTokenSource();
    stop.Cancel();
    try { await inputs.Resolve(original, stop.Token); throw new Exception("取消未生效"); }
    catch (OperationCanceledException) { }
    var ok = await inputs.Resolve(original, default);
    Check(ok is ResolvedInput { Catalog.Site: "campus" } && last.Calls == before + 1, "R3 空目录、取消、重试不改道");
    var legacy = new Bookmark("旧讲义", lesson, null);
    var saved = legacy with { Site = last.Id };
    Check(legacy.Matches(new("campus", lesson), sites) && saved.Matches(new("public", lesson), sites)
        && !saved.Matches(new("campus", lesson), sites), "R4 旧收藏与新收藏分开判断");
    var history = new Output(new(last.Id, "item"), "old.pdf", new());
    var bound = inputs.Prepare(lesson, saved.Site, [history]).Single();
    Check(await inputs.Resolve(bound, default) is ResolvedInput { Catalog.Site: "public" }
        && bound.History!.Single() == history, "R4 同域新入口不改写历史来源与规格");
    var missing = inputs.Prepare(other, "gone").Single();
    Check(await inputs.Resolve(missing, default) is InputFailure failure2 && failure2.Reason.Contains("原处理方")
        && last.Calls == before + 2, "R4 原处理方缺失不转交");
}
var numbers = new Documents("numbers", s => s.StartsWith('#'));
{
    var library = new Documents("library", _ => true);
    var resolver = new InputResolver(new Sites([library, last], [], new(WebInputs.Candidates, last.Id)));
    var request = resolver.Prepare(lesson, library.Id, [new(new("docs", "book"), "book.pdf", new())]).Single();
    int calls = last.Calls;
    foreach (var wrongSite in new[] { last.Id, "unregistered" })
    {
        library.Catalog = new(wrongSite, "图书馆", "canonical", null, new("root", "资料"), null, [], [], []);
        Check(await resolver.Resolve(request, default) is InputFailure failure
            && failure.Request == request && failure.LoginSite == null && last.Calls == calls,
            "拒绝返回不同入口，保留原请求和规格且不转交 " + wrongSite);
    }
    library.Catalog = new(library.Id, "图书馆", "canonical", null, new("book", "书")
    {
        LoaderSite = "campus", File = new("docs", "book", "讲义", "pdf", "", "", "doc")
    }, null, [], [], []);
    Check(await resolver.Resolve(request, default) is ResolvedInput { Catalog.Source: "canonical",
        Catalog.Root.LoaderSite: "campus", Catalog.Root.File.Site: "docs" }, "允许规范地址、独立文件处理方及授权方");
    library.Catalog.Root.Children.Add(new("book", "重复位置"));
    Check(await resolver.Resolve(request, default) is InputFailure duplicate && duplicate.Reason.Contains("重复节点"),
        "初始树冲突不能作为解析成功结果进入收藏");
}
var books = new Sites([numbers, campus], [], new(
    text => text.Split(' ').Where(x => x.StartsWith('#')).Select(x => (text.IndexOf(x, StringComparison.Ordinal), x)),
    numbers.Id));
Check(books.Match("42") == campus && books.Match("图书 #77") == numbers, "非网址的图书编号同样能使用通用路由");
var ambiguous = new Sites([campus, partner], []);
Check(!new Bookmark("旧记录", "42", null).Matches(new("campus", "42"), ambiguous), "旧记录同级歧义不猜测");
Check(new InputResolver(new Sites([campus], [])).Prepare(other).Single().Source.Site == null, "没有注册兜底时不接管未知站点");
var rewritten = new Documents("context", _ => false, s => s.StartsWith("课程分享") ? ["local-id"] : []);
var unresolved = new InputResolver(new Sites([last, rewritten], [], new(WebInputs.Candidates, last.Id)))
    .Prepare($"课程分享 {lesson}");
Check(unresolved.Length == 2 && unresolved[0].Source.Site == rewritten.Id && unresolved[1].Source.Site == null,
    "无法定位分享编号来自哪个地址时不外发");
try { _ = new Sites([last], [], new(WebInputs.Candidates, last.Id, last.Id)); throw new Exception("重复配置"); }
catch (InvalidOperationException) { Console.WriteLine("PASS 入口角色重复被拒绝"); }

sealed class Documents(string id, Func<string, bool> match, Func<string, string[]>? extract = null) : ISite
{
    public string Id => id;
    public string Name => id;
    public int Calls { get; private set; }
    public string? Last { get; private set; }
    public Exception? Error { get; set; }
    public Catalog? Catalog { get; set; }
    public bool Matches(string input) => match(input);
    public IEnumerable<string> ExtractInputs(string text) => extract?.Invoke(text) ?? [];
    public Task<Catalog> Resolve(string input, CancellationToken token)
    {
        Calls++;
        Last = input;
        if (Error != null) throw Error;
        return Task.FromResult(Catalog ?? new Catalog(Id, Id, input, null, new("root", Id), null, [], [], []));
    }
    public Task<Availability> Inspect(Resource file, Options options, CancellationToken token) => throw new NotSupportedException();
    public Task Download(Output output, string work, bool restart, IProgress<Transfer> progress, CancellationToken token)
        => throw new NotSupportedException();
}
