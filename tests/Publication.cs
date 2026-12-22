#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Text;
using System.Text.Json;
using System.Net;
using VideoDownload.Core;
using VideoDownload.Manifests;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Infrastructure.Network;

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    Console.WriteLine("PASS " + name);
}
static Manifest Sample() => ManifestFormat.Parse(File.ReadAllBytes("docs/subscriptions/fluids.json"));
var original = Sample();
var mine = Sample();
var remote = Sample();
mine.Items[0].MainlandUrl = "https://example.org/local";
remote.Items[0].Title = "新版章节";
remote.Items[1].Children!.Add(new ManifestNode { Id = "added", Title = "新增", Type = "link", Url = "https://example.org/new" });
var merged = new ManifestMerge(original, mine, remote);
var result = merged.Resolve([]);
Check(merged.Added == 1 && result.Items[0].MainlandUrl == mine.Items[0].MainlandUrl &&
    result.Items[0].Title == "新版章节" && result.Outline().Count() == 8, "保留手工链接并合并新课与改名");
remote.Items[0].MainlandUrl = "https://example.org/remote";
var conflict = new ManifestMerge(original, mine, remote);
Check(conflict.Conflicts.Single().Path.EndsWith("大陆链接") &&
    conflict.Resolve([false]).Items[0].MainlandUrl == mine.Items[0].MainlandUrl &&
    conflict.Resolve([true]).Items[0].MainlandUrl == remote.Items[0].MainlandUrl, "同字段冲突可以分别选择");
remote.Items.RemoveAt(0);
var deletion = new ManifestMerge(original, mine, remote);
Check(deletion.Resolve([true]).Items.Count == 1 && deletion.Resolve([false]).Items.Count == 2, "删除与本地修改冲突");
var moved = Sample();
var item = moved.Items[0].Children![0];
moved.Items[0].Children!.RemoveAt(0);
moved.Items[1].Children!.Add(item);
remote = Sample();
remote.Items[0].Children![0].Title = "远端改名";
var combined = new ManifestMerge(original, moved, remote).Resolve([]);
Check(combined.Items[1].Children!.Last().Title == "远端改名" && combined.Outline().Count() == 7, "跨章节移动与远端改名只出现一次");

var home = Directory.CreateTempSubdirectory("shiliu-publication-");
try
{
    var local = new LocalData(home.FullName);
    var store = new ManifestFiles(local);
    var library = new ManifestLibrary(store);
    var path = local.Location("user.json");
    File.WriteAllBytes(path, ManifestFormat.Export(original));
    var row = library.Open(path);
    var draft = library.Edit(row);
    new ManifestEditor(draft).Change(() => draft.Document.Title = "修改中");
    library.Save(draft);
    library.Load();
    row = library.Entries.Single();
    Check(row.Working!.Document.Title == "修改中" && row.Document.Title == original.Title, "未保存恢复与已保存内容在同一行");
    library.SaveOriginal(row.Working);
    library.Load();
    row = library.Entries.Single();
    Check(row.Document.Title == "修改中" && row.Working == null && row.Source == path, "原文件保存并重启");
    library.Restore(row);
    Check(row.Document.Title == original.Title, "恢复保存前版本");
    draft = library.Edit(row);
    new ManifestEditor(draft).Change(() => draft.Document.Title = "修改标题");
    File.AppendAllText(path, " ");
    try { library.SaveOriginal(draft); throw new Exception("覆盖了外部修改"); }
    catch (IOException) { Check(File.ReadAllText(path).EndsWith(' '), "外部变化拒绝覆盖"); }
    library.Refresh(row);
    var next = ManifestFormat.Export(remote);
    row.Pending = new PendingWrite(ManifestLibrary.Hash(next), null);
    library.Save(row);
    library.Load();
    row = library.Entries.Single();
    Check(row.Pending == null && row.Document.Title == original.Title, "未落盘时中断恢复原记录");
    row.Pending = new PendingWrite(ManifestLibrary.Hash(next), null);
    library.Save(row);
    File.WriteAllBytes(path, next);
    library.Load();
    row = library.Entries.Single();
    Check(row.Pending == null && row.LastHash == ManifestLibrary.Hash(next) &&
        row.Document.Items[0].Children![0].Title == "远端改名", "文件已替换时中断可完成提交");
}
finally { home.Delete(true); }

var budget = new Bandwidth();
budget.Configure(2, 0);
var handler = new Mock();
using var resolver = new SubscriptionSources(budget, handler);
var source = resolver.Open("https://gitee.com/crownclowngx/download-resource/blob/master/PIRSA.json");
var index = await source.Check(null, default);
var same = await source.Check(index, default);
Check(handler.Count == 3 && same.Items.Single().Version.ContentId == index.Items.Single().Version.ContentId,
    "检查只请求分支与目录，304 保留目录且不取清单");
foreach (var code in new[] { "redirect", "mismatch", "large" })
{
    handler.Mode = code;
    try
    {
        await source.Fetch("pirsa-courses", index.Items[0].Version, default);
        throw new Exception("未拒绝异常响应");
    }
    catch (InvalidDataException) { Check(true, "拒绝异常发布 " + code); }
}

sealed class Mock : HttpMessageHandler
{
    public int Count;
    public string Mode = "";
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        Count++;
        var sha = new string('a', 40);
        var path = req.RequestUri!.AbsolutePath;
        if (req.RequestUri.Host != "gitee.com") throw new Exception("意外外部访问");
        var r = new HttpResponseMessage();
        if (path.Contains("branches/"))
        {
            if (Count == 3 && req.Headers.IfNoneMatch.Any()) r.StatusCode = HttpStatusCode.NotModified;
            r.Headers.ETag = new("\"test\"");
            r.Content = new StringContent(JsonSerializer.Serialize(new { commit = new { sha } }));
        }
        else if (path.Contains("git/trees/"))
            r.Content = new StringContent(JsonSerializer.Serialize(new { sha, truncated = false, tree = new[] {
                new { path = "PIRSA.json", type = "blob", mode = "100644", sha, size = 2 } } }));
        else if (Mode == "redirect")
        {
            r.StatusCode = HttpStatusCode.Redirect;
            r.Headers.Location = new Uri("https://example.org/file");
        }
        else if (Mode == "large") r.Content = new ByteArrayContent(new byte[ManifestFormat.MaxBytes + 1]);
        else if (Mode == "mismatch") r.Content = new StringContent("{}");
        else throw new Exception("不应访问正文");
        return Task.FromResult(r);
    }
}
