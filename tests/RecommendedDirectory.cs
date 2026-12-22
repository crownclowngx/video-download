#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VideoDownload.Core;
using VideoDownload.Infrastructure;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Manifests;
using VideoDownload.Providers.Slmath;

static void Check(bool success, string title)
{
    if (!success) throw new Exception(title);
    Console.WriteLine("PASS " + title);
}

static byte[] Data(string name, string id = "book") => ManifestFormat.Export(new Manifest
{
    SchemaVersion = 1, Title = name, Id = id, Author = "教师", Tags = ["数学"], DescriptionText = "导读\n\nCourse overview",
    Items = [new ManifestNode { Id = "topic-1", Type = "group", Title = name,
        Tags = ["曲面", "Surfaces"], DescriptionText = "中文简介\n\nEnglish overview" + new string('长', 4500),
        Children = [new ManifestNode { Id = "lesson", Type = "source", Title = "第一讲",
            Url = "https://player.vimeo.com/video/1234", DescriptionText = "讲者\nhttps://www.slmath.org/workshops/1/schedules/2" }] }]
});

var temp = Directory.CreateTempSubdirectory("shiliu-directory-");
try
{
    var local = new LocalData(temp.FullName);
    var store = new PublicationStore(local);
    var library = new ManifestLibrary(new ManifestFiles(local));
    var http = new DirectoryServer();
    var budget = new Bandwidth();
    budget.Configure(3, 0);
    using var resolver = new SubscriptionSources(budget, http);
    RecommendedCourses Start() => new(new GiteeDirectory(resolver), store, new Subscriptions(resolver, store, library));
    var courses = Start();
    http.Files["a.json"] = Data("第一份");
    http.Files["helper.zip"] = [1];
    await courses.Check(default);
    var first = courses.Rows().Single();
    Check(first.Matches("数学") && first.Item.Summary == "导读\n\nCourse overview" && first.Matches("overview") &&
        first.Item.Publisher == "教师" &&
        http.Raw == 1 && library.Entries.Count == 0, "读取标题、作者、简介和标签，忽略 ZIP，不自动安装");
    var installed = await first.Catalog.Fetch(first.Item, first.Item.Version, default);
    first.Catalog.Install(installed, null, installed.Original);
    library.Load();
    courses = Start();
    courses.Load();
    await courses.Check(default);
    Check(http.Raw == 2 && http.Trees == 1 && courses.Rows().Single() is { Entry: not null, Changed: false },
        "重启后按文件地址找回原订阅，304 不重复读取清单");
    http.Revision++;
    http.Files["folder/课程 B.JSON"] = Data("另一份");
    http.Files["broken.json"] = Encoding.UTF8.GetBytes("{");
    await courses.Check(default);
    var second = courses.Rows().Single(r => r.Item.Title == "另一份");
    Check(second.Entry == null && !second.Changed && courses.Rows().Count() == 2 && http.Raw == 4,
        "发现子目录中同编号的独立清单，跳过无效 JSON，不重取旧正文");
    http.Revision++;
    http.Files.Remove("broken.json");
    http.Files["a.json"] = Data("改名");
    http.Files["topic.json"] = Data("专题", "slmath-2026");
    await courses.Check(default);
    Check(courses.Rows().Single(r => r.Changed).Item.Title == "改名" && http.Raw == 6, "增量检查只读取变化的文件");
    var topic = courses.Rows().Single(r => r.Item.Id == "slmath-2026");
    var body = await topic.Catalog.Fetch(topic.Item, topic.Item.Version, default);
    var entry = topic.Catalog.Install(body, null, body.Original);
    var sites = new Sites([], []);
    var input = new InputResolver(sites);
    var site = new ManifestDownloads(library, sites, input, new SlmathOverview());
    sites.All.Add(site.Id, site);
    var request = ManifestDownloads.Request(entry, entry.Document.Items[0], false);
    var selection = new Selection(((ResolvedInput)await input.Resolve(request, default)).Catalog);
    selection.Select(selection.Catalog.Scopes.Single(x => x.Label == "综合").Targets);
    await selection.ResolveSelected(default);
    var (node, output) = selection.Plan(temp.FullName).Single();
    library.Load();
    var preview = await site.Preview(node.File!, output.Options, default);
    Check(preview!.Text!.Contains("第一讲") && preview.Text.Contains("讲者") && output.Path.EndsWith(".md") &&
        preview.Text.Contains("中文简介") && preview.Text.Contains("English overview") && preview.Text.Contains("曲面 · Surfaces"),
        "仅选综合时不解析视频，重启可预览");
    Directory.CreateDirectory(Path.GetDirectoryName(output.Path)!);
    await site.Download(output, temp.FullName, false, new Progress<Transfer>(), default);
    Check(File.ReadAllText(output.Path) == preview.Text && preview.Text.IndexOf("/schedules/2") > 4500,
        "综合 Markdown 保留双语介绍、标签和长文末尾的讲次链接");
    File.AppendAllText(entry.Source!, " ");
    try { await site.Inspect(node.File!, output.Options, default); throw new Exception("未复查清单"); }
    catch (InvalidDataException) { Check(true, "清单变化后拒绝旧文档任务"); }

    http.Revision++;
    http.Files.Clear();
    http.Truncated = true;
    try { await courses.Check(default); throw new Exception("未拒绝截断"); }
    catch (InvalidDataException) { Check(courses.Rows().Count() == 3, "截断目录保留原缓存"); }
    http.Truncated = false;
    await courses.Check(default);
    Check(!courses.Rows().Any() && library.Entries.Count == 2 && library.Entries.All(e => File.Exists(e.Source)),
        "最后一份推荐下架，保留本地清单");
}
finally { temp.Delete(true); }

sealed class DirectoryServer : HttpMessageHandler
{
    public Dictionary<string, byte[]> Files = [];
    public int Revision = 1, Trees, Raw;
    public bool Truncated;
    private static string Blob(byte[] data) =>
        Convert.ToHexStringLower(SHA1.HashData([.. Encoding.ASCII.GetBytes($"blob {data.Length}\0"), .. data]));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var path = Uri.UnescapeDataString(req.RequestUri!.AbsolutePath);
        var sha = Revision.ToString("x40");
        var result = new HttpResponseMessage();
        if (path.EndsWith("/branches/master"))
        {
            result.Headers.ETag = new($"\"{sha}\"");
            if (req.Headers.IfNoneMatch.Contains(result.Headers.ETag)) result.StatusCode = HttpStatusCode.NotModified;
            result.Content = new StringContent(JsonSerializer.Serialize(new { commit = new { sha } }));
        }
        else if (path.EndsWith("/trees/" + sha) && req.RequestUri.Query == "?recursive=1")
        {
            Trees++;
            result.Content = new StringContent(JsonSerializer.Serialize(new { sha, truncated = Truncated,
                tree = Files.Select(x => new { path = x.Key, type = "blob", mode = "100644", sha = Blob(x.Value), size = x.Value.Length }) }));
        }
        else
        {
            Raw++;
            result.Content = new ByteArrayContent(Files[path.Split("/raw/" + sha + "/")[1]]);
        }
        return Task.FromResult(result);
    }
}
