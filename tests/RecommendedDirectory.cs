#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.IO.Compression;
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
    var directory = new GiteeDirectory(new GiteeRepository(resolver, local));
    var subscriptions = new Subscriptions(resolver, store, library, directory);
    var courses = new RecommendedCourses(directory, store, subscriptions);
    courses.Load();
    Check(http.Requests == 0 && !Directory.Exists(local.Location("recommended.git")), "启动不建仓也不访问仓库");
    http.Files["a.json"] = Data("第一份");
    http.Files["helper.zip"] = [1];
    http.Publish();
    await courses.Check(default);
    var first = courses.Rows().Single();
    Check(first.Matches("a.json") && http.Raw == 0 && library.Entries.Count == 0,
        "目录只含树和提交，不取 ZIP 和清单正文");
    Check((await first.Catalog.History(first.Item, default)).Length == 1 && http.Raw == 0, "历史只读本地提交");
    var manual = subscriptions.Open(first.Catalog.Address.Replace("/blob/", "/raw/"));
    try { await manual.Check(default); throw new Exception("手贴链接进入推荐仓库"); }
    catch (HttpRequestException) { Check(http.Manual == 1, "手贴同地址仍使用原有 Gitee API"); }
    var installed = await first.Catalog.Fetch(first.Item, first.Item.Version, default);
    first.Catalog.Install(installed, null, installed.Original);
    Check(http.Raw == 1 && courses.Rows().Single().Matches("数学") && installed.Recommended &&
        !installed.Options.Startup, "首次点下载只取一份正文，并补全标题、简介与标签");
    library.Load();
    directory = new GiteeDirectory(new GiteeRepository(resolver, local));
    subscriptions = new Subscriptions(resolver, store, library, directory);
    courses = new RecommendedCourses(directory, store, subscriptions);
    courses.Load();
    var n = http.Requests;
    var row = courses.Rows().Single();
    await subscriptions.Check(row.Entry!, false, true, () => true, default);
    Check(n == http.Requests && row.Item.Title == "第一份", "离线重启从缓存恢复，启动不下载");
    await courses.Check(default);
    Check(http.Raw == 1 && http.Trees == 1 && courses.Rows().Single() is { Entry: not null, Changed: false },
        "分支不变复用目录");
    http.Files["folder/课程 B.JSON"] = Data("另一份");
    http.Files["broken.json"] = Encoding.UTF8.GetBytes("{");
    http.Publish();
    await courses.Check(default);
    var second = courses.Rows().Single(r => r.Item.Title == "课程 B");
    Check(second.Entry == null && !second.Changed && courses.Rows().Count() == 3 && http.Raw == 1 && http.Incremental,
        "增量发现子目录新文件，未经选择不读取正文");
    var broken = courses.Rows().Single(r => r.Item.Title == "broken");
    try { await broken.Catalog.Fetch(broken.Item, broken.Item.Version, default); throw new Exception("未拒绝无效文件"); }
    catch (JsonException) { Check(library.Entries.Count == 1, "点击时拒绝无效文件，不安装"); }
    http.Files.Remove("broken.json");
    http.Files["a.json"] = Data("改名");
    http.Files["topic.json"] = Data("专题", "slmath-2026");
    http.Publish();
    await courses.Check(default);
    var changed = courses.Rows().Single(r => r.Changed);
    Check(changed.Item.Id == "book" && http.Raw == 2 && await changed.Catalog.Forward(changed.Entry!, changed.Item, default),
        "增量检查不取正文，重启后仍使用 Git 检查祖先关系");
    var stale = await first.Catalog.Fetch(first.Item, first.Item.Version, default);
    Check(stale.Original.Title == "第一份", "分支变化不影响按先前目录下载");
    var history = await changed.Catalog.History(changed.Item, default);
    Check(history.Length == 2 && (await changed.Catalog.Fetch(changed.Item, history.Last(), default)).Original.Title == "第一份",
        "历史恢复读取固定提交的对象");
    var topic = courses.Rows().Single(r => r.Item.Title == "topic");
    var body = await topic.Catalog.Fetch(topic.Item, topic.Item.Version, default);
    var entry = topic.Catalog.Install(body, null, body.Original);
    var sites = new Sites([], []);
    var input = new InputResolver(sites);
    var site = new ManifestDownloads(library, sites, input, [new BookOverview(), new SlmathOverview()]);
    sites.All.Add(site.Id, site);
    var book = library.Entries.Single(e => e.Document.Id == "book");
    var chapter = book.Document.Items.Single();
    var single = ManifestDownloads.Request(book, chapter.Children!.Single(), false);
    var picked = new Selection(((ResolvedInput)await input.Resolve(single, default)).Catalog);
    var summary = picked.Plan(temp.FullName).Single();
    Check(summary.Output.Path == Path.Combine(temp.FullName, chapter.Title, "综合.md") &&
        (await site.Preview(summary.Node.File!, new(), default))?.Text == chapter.DescriptionText,
        "从图书单条资源进入时在所属章提供说明，未解析正文也可预览");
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
    var association = new ManifestFiles(local);
    var index = association.Load(entry.Key);
    library.Save(entry with { LastHash = ManifestLibrary.Hash([]) });
    try { await site.Inspect(node.File!, output.Options, default); throw new Exception("未复查关联"); }
    catch (InvalidDataException) { Check(true, "已解析的综合资料不会沿用已变更的清单关联"); }
    finally { association.Save(entry.Key, index); }
    Check((await site.Preview(node.File!, output.Options, default))?.Text == preview.Text,
        "原关联恢复后可复用同版综合资料");
    File.AppendAllText(entry.Source!, " ");
    try { await site.Inspect(node.File!, output.Options, default); throw new Exception("未复查清单"); }
    catch (InvalidDataException) { Check(true, "清单变化后拒绝旧文档任务"); }

    http.Files["a.json"] = Data("换了清单", "another");
    http.Publish();
    await courses.Check(default);
    var replaced = courses.Rows().Single(r => r.Item.Id == "book");
    try { await replaced.Catalog.Fetch(replaced.Item, replaced.Item.Version, default); throw new Exception("未拒绝换号"); }
    catch (InvalidDataException) { Check(replaced.Entry!.Document.Title == "第一份", "同路径换号不可覆盖原清单"); }
    http.Files.Clear();
    http.Publish();
    http.Truncated = true;
    try { await courses.Check(default); throw new Exception("未拒绝截断"); }
    catch (InvalidDataException) { Check(courses.Rows().Count() == 3, "截断目录保留原缓存"); }
    http.Truncated = false;
    await courses.Check(default);
    Check(!courses.Rows().Any() && library.Entries.Count == 2 && library.Entries.All(e => File.Exists(e.Source)),
        "最后一份推荐下架，保留本地清单");
}
finally
{
    foreach (var file in temp.EnumerateFiles("pack-*", SearchOption.AllDirectories)) file.IsReadOnly = false;
    temp.Delete(true);
}

sealed class BookOverview : IManifestOverview
{
    public bool Applies(Manifest document, ManifestNode group) => document.Id == "book" && group.Type == "group";
    public bool IncludeForDescendants => true;
    public string Render(Manifest document, ManifestNode group) => group.DescriptionText!;
}

// 用独立生成的小仓库验证实际 Git v2 请求、分包和缓存，不调用系统 Git。
sealed class DirectoryServer : HttpMessageHandler
{
    public Dictionary<string, byte[]> Files = [];
    public int Requests, Trees, Raw, Manual;
    public bool Truncated, Incremental;
    private readonly Dictionary<string, byte[]> blobs = [];
    private readonly Dictionary<string, byte[]> commits = [];
    private string? head;

    private static string Id(string kind, byte[] data) =>
        Convert.ToHexStringLower(SHA1.HashData([.. Encoding.ASCII.GetBytes($"{kind} {data.Length}\0"), .. data]));

    public void Publish()
    {
        List<(int Type, byte[] Data)> objects = [];
        string Tree(string prefix)
        {
            using var buffer = new MemoryStream();
            var children = Files.Keys.Where(p => p.StartsWith(prefix)).Select(p => p[prefix.Length..].Split('/')[0]);
            foreach (var name in children.Distinct().Order(StringComparer.Ordinal))
            {
                string key = prefix + name;
                bool file = Files.TryGetValue(key, out var bytes);
                var id = file ? Id("blob", bytes!) : Tree(key + "/");
                if (file) blobs[id] = bytes!;
                buffer.Write(Encoding.UTF8.GetBytes((file ? "100644 " : "40000 ") + name + "\0"));
                buffer.Write(Convert.FromHexString(id));
            }
            var tree = buffer.ToArray();
            objects.Add((2, tree));
            return Id("tree", tree);
        }
        var parent = head == null ? "" : $"parent {head}\n";
        var author = $"Editor <editor@example.org> {1700000000 + commits.Count} +0800";
        var commit = Encoding.UTF8.GetBytes($"tree {Tree("")}\n{parent}author {author}\ncommitter {author}\n\n更新\n");
        objects.Add((1, commit));
        head = Id("commit", commit);
        commits[head] = Pack(objects);
    }

    private static byte[] Pack(List<(int Type, byte[] Data)> objects)
    {
        using var pack = new MemoryStream();
        pack.Write("PACK"u8);
        pack.Write([0, 0, 0, 2, 0, 0, 0, (byte)objects.Count]);
        foreach (var (type, data) in objects)
        {
            int value = type << 4 | (data.Length & 15);
            for (int n = data.Length >> 4; n != 0; n >>= 7)
            {
                pack.WriteByte((byte)(value | 128));
                value = n & 127;
            }
            pack.WriteByte((byte)value);
            if (data.Length == 0)
            {
                pack.Write([0x78, 0x9c, 3, 0, 0, 0, 0, 1]);
                continue;
            }
            using var stream = new ZLibStream(pack, CompressionLevel.Fastest, true);
            stream.Write(data, 0, data.Length);
        }
        pack.Write(SHA1.HashData(pack.ToArray()));
        return pack.ToArray();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        Requests++;
        if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/api/v5/repos/crownclowngx/download-resource/branches/master")
        {
            Manual++;
            return new(System.Net.HttpStatusCode.TooManyRequests);
        }
        if (req.Method != HttpMethod.Post || req.RequestUri!.AbsoluteUri !=
            "https://gitee.com/crownclowngx/download-resource.git/git-upload-pack" ||
            req.Headers.GetValues("Git-Protocol").Single() != "version=2") throw new Exception("意外请求");
        var body = await req.Content!.ReadAsStringAsync(ct);
        using var buffer = new MemoryStream();
        void Packet(byte[] data)
        {
            buffer.Write(Encoding.ASCII.GetBytes($"{data.Length + 4:x4}"));
            buffer.Write(data);
        }
        if (body.Contains("command=ls-refs")) Packet(Encoding.ASCII.GetBytes($"{head} refs/heads/master\n"));
        else
        {
            var id = body.Substring(body.IndexOf("want ", StringComparison.Ordinal) + 5, 40);
            byte[] pack;
            if (body.Contains("filter blob:none\n"))
            {
                Trees++;
                Incremental = body.Contains("have ");
                pack = commits[id];
            }
            else
            {
                Raw++;
                pack = Pack([(3, blobs[id])]);
            }
            Packet("packfile\n"u8.ToArray());
            Packet([1, .. pack[..10]]);
            Packet([1, .. pack[10..]]);
        }
        if (!Truncated) buffer.Write("0000"u8);
        return new() { Content = new ByteArrayContent(buffer.ToArray()) };
    }
}
