#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Manifests;

static void Check(bool ok, string description)
{
    if (!ok) throw new Exception(description);
    Console.WriteLine("PASS " + description);
}
var root = Directory.CreateTempSubdirectory("shiliu-subscriptions-");
try
{
    var local = new LocalData(root.FullName);
    var store = new PublicationStore(local);
    var library = new ManifestLibrary(new ManifestFiles(local));
    var http = new SampleServer();
    var budget = new Bandwidth();
    budget.Configure(3, 0);
    using var resolver = new SubscriptionSources(budget, http);
    Subscriptions Start() => new(resolver, store, library,
        new Recommendations(resolver.Open(SubscriptionSources.Featured), store, library));
    var subs = Start();
    var a = "https://courses.example.org/file.json";
    var b = "https://cdn.example.org/file.json";
    Check(subs.Open(SubscriptionSources.Featured.Replace("blob", "raw")).Address == SubscriptionSources.Featured,
        "Gitee 的原始地址与文件页指向同一订阅");
    var git = subs.Open("https://raw.githubusercontent.com/Owner/Book/refs/heads/main/classes/A.json");
    Check(git.Address == "https://github.com/owner/book/blob/main/classes/A.json", "GitHub 地址规范化");
    var pinned = await git.Preview(default);
    Check(pinned.Version.Revision == new string('a', 40) && http.Pinned, "GitHub 多级目录按指定提交读取并校验文件");
    foreach (var bad in new[] { "https://127.0.0.1/x", "http://example.org/a", a + "?token=secret",
        "https://abc:pass@example.org/a", "file:///C:/test", "https://github.com/example/book" })
    {
        try { subs.Open(bad); throw new Exception("地址校验未生效"); }
        catch (InvalidDataException) { }
    }
    Check(!subs.Entries.Any(), "拒绝非公开地址，预览不保存");
    var first = subs.Open(a + "#chapter");
    var one = await first.Preview(default);
    var row = subs.Subscribe(first, one, new());
    var file = row.Source!;
    Check(ReferenceEquals(subs.Subscribe(first, one, new()), row) && subs.Find(a) == row, "重复地址共用一行");
    var second = subs.Open(b);
    var other = subs.Subscribe(second, await second.Preview(default), new(Startup: false));
    Check(other.Document.Id == row.Document.Id && other.Source != file, "同编号不同来源独立保存");
    library.Load();
    subs = Start();
    row = subs.Find(a)!;
    other = subs.Find(b)!;
    Task Startup(ShelfEntry entry) => subs.Check(entry, false, true, () => true, default);
    int reads = http.Reads;
    await Startup(other);
    Check(http.Heads == 0 && http.Reads == reads, "重启后保留停用设置");
    await Startup(row);
    Check(http.Heads == 1 && http.Reads == reads && http.Conditional && !subs.For(row).Changed,
        "ETag 条件检查未读取正文");
    http.Number++;
    await Startup(row);
    Check(subs.For(row).Changed && http.Reads == reads && row.Document.Revision == "1", "默认只提示更新");
    subs.Configure(row, new(Automatic: true));
    await Startup(row);
    Check(row.Document.Revision == "2" && row.Source == file && other.Document.Revision == "1" &&
        !subs.For(row).Changed, "自动更新只替换指定的原文件");
    http.Number++;
    var draft = library.Edit(row);
    new ManifestEditor(draft).Change(() => draft.Document.Title = "我自己的标题");
    library.Save(draft);
    await Startup(row);
    Check(row.Working == draft && row.Document.Revision == "2", "跳过未保存编辑");
    library.SaveOriginal(draft);
    await Startup(row);
    Check(row.Modified && row.Document.Title == "我自己的标题" && row.Document.Revision == "2", "跳过本地改动");
    http.Fail = true;
    await Startup(row);
    Check(subs.For(row).Error != null && row.Document.Title == "我自己的标题", "断网保留离线清单");
    http.Fail = false;
    http.NoMarker = true;
    reads = http.Reads;
    await Startup(row);
    Check(subs.For(row).NeedsFullCheck && http.Reads == reads && subs.For(row).Error == null, "无版本信息不自动下载");
    subs.Configure(row, new(FullCheck: true));
    await Startup(row);
    Check(subs.For(row).Changed && http.Reads == reads + 1, "明确允许后才下载比较");
    http.NoMarker = false;
    http.UseDate = true;
    var moved = subs.Open("https://courses.example.org/new");
    var preview = await moved.Preview(default);
    subs.Subscribe(moved, preview, new(), row, row.Document);
    await Startup(row);
    Check(row.Source == file && subs.Find(a) == null && subs.For(row).Error == null && http.DateCondition,
        "更换地址保留同一文件并使用 Last-Modified");
    subs.Configure(row, null);
    library.Restore(row);
    library.Load();
    Check(subs.Entries.Count() == 1 && library.Entries.Count == 2 && File.Exists(file), "退订后恢复和重启均不重新订阅");
    var digest = a + ".sha256";
    var verified = subs.Open(a, digest);
    var installed = subs.Subscribe(verified, await verified.Preview(default), new(Digest: digest, Automatic: true));
    http.Number++;
    http.InvalidDigest = true;
    await Startup(installed);
    Check(subs.For(installed).Error != null && installed.Document.Revision == "3", "摘要校验失败保留本地版本");
    http.InvalidDigest = false;
    await Startup(installed);
    Check(installed.Document.Revision == "4" && subs.For(installed).Error == null, "可重试 SHA-256 更新");
    http.Number++;
    http.OtherId = true;
    await Startup(installed);
    Check(installed.Document.Revision == "4" && subs.For(installed).Error != null, "远端替换清单编号时阻止覆盖");
    http.OtherId = false;
    http.OnHead = () => subs.Configure(subs.Find(b)!, null);
    await subs.Check(subs.Find(b)!, false, false, () => true, default);
    Check(subs.Find(b) == null, "检查过程中退订不会被重新写入");
}
finally { root.Delete(true); }

sealed class SampleServer : HttpMessageHandler
{
    public int Reads, Heads, Number = 1;
    public bool Conditional, DateCondition, Fail, NoMarker, UseDate, InvalidDigest, OtherId, Pinned;
    public Action? OnHead;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        if (Fail) throw new HttpRequestException();
        var uri = req.RequestUri!;
        var data = ManifestFormat.Export(new Manifest
        {
            SchemaVersion = 1, Id = OtherId ? "changed" : "sample", Title = "样本", Revision = Number.ToString(),
            Items = [new ManifestNode { Id = "intro", Type = "link", Title = "介绍", Url = "https://example.org/hello" }]
        });
        static Task<HttpResponseMessage> Json(object value) =>
            Task.FromResult(new HttpResponseMessage { Content = new StringContent(JsonSerializer.Serialize(value)) });
        string commit = new('a', 40), root = new('b', 40), sub = new('c', 40);
        if (uri.Host == "api.github.com")
        {
            if (uri.AbsolutePath.EndsWith("branches/main")) return Json(new { commit = new { sha = commit } });
            if (uri.AbsolutePath.EndsWith("git/commits/" + commit)) return Json(new { tree = new { sha = root } });
            if (uri.AbsolutePath.EndsWith("git/trees/" + root)) return Json(new { sha = root, truncated = false,
                tree = new[] { new { path = "classes", type = "tree", sha = sub } } });
            if (!uri.AbsolutePath.EndsWith("git/trees/" + sub)) throw new Exception("错误的目录");
            var hash = Convert.ToHexStringLower(SHA1.HashData(Encoding.ASCII.GetBytes($"blob {data.Length}\0").Concat(data).ToArray()));
            return Json(new { sha = sub, truncated = false,
                tree = new[] { new { path = "A.json", mode = "100644", type = "blob", sha = hash, size = data.Length } } });
        }
        if (uri.Host == "raw.githubusercontent.com") Pinned = uri.AbsolutePath == $"/owner/book/{commit}/classes/A.json";
        if (uri.AbsolutePath.EndsWith(".sha256"))
            return Task.FromResult(new HttpResponseMessage { Content =
                new StringContent(InvalidDigest ? new string('a', 64) : ManifestLibrary.Hash(data) + "  file.json") });
        var head = req.Method == HttpMethod.Head;
        var response = new HttpResponseMessage { Content = new ByteArrayContent(head ? [] : data) };
        if (head) { Heads++; OnHead?.Invoke(); }
        else Reads++;
        if (UseDate)
        {
            response.Content.Headers.LastModified = DateTimeOffset.UnixEpoch.AddDays(Number);
            DateCondition = req.Headers.IfModifiedSince == response.Content.Headers.LastModified;
        }
        else if (!NoMarker)
        {
            response.Headers.ETag = new($"\"v{Number}\"");
            if (req.Headers.IfNoneMatch.Contains(response.Headers.ETag))
            {
                Conditional = true;
                response.StatusCode = HttpStatusCode.NotModified;
            }
        }
        return Task.FromResult(response);
    }
}
