#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using VideoDownload.Core;
using VideoDownload.Infrastructure;
using VideoDownload.Providers.Slmath;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Manifests;

var temp = Directory.CreateTempSubdirectory("shiliu-public-");
try
{
    var local = new LocalData(temp.FullName);
    var budget = new Bandwidth();
    budget.Configure(3, 0);
    using var resolver = new SubscriptionSources(budget);
    var library = new ManifestLibrary(new ManifestFiles(local));
    var store = new PublicationStore(local);
    var git = new GiteeDirectory(new GiteeRepository(resolver, local));
    var subscriptions = new Subscriptions(resolver, store, library, git);
    var directory = new RecommendedCourses(git, store, subscriptions);
    await directory.Check(default);
    foreach (var listing in directory.Rows())
        Console.WriteLine($"PASS 发现 {listing.Item.Title} {listing.Catalog.Address}");
    var (catalog, item) = directory.Rows().Single(r => r.Catalog.Address.EndsWith("/PIRSA.json"));
    Console.WriteLine($"PASS 目录 {item.Version.Revision} {item.Version.Bytes}");
    var commits = await catalog.History(item, default);
    Console.WriteLine($"PASS 历史 {commits.Length}");
    var release = await catalog.Fetch(item, commits.First(), default);
    if (release.Version.ContentId != item.Version.ContentId) throw new Exception("版本不一致");
    var shared = subscriptions.Open(catalog.Address.Replace("/blob/", "/raw/"));
    if (shared.Address != catalog.Address) throw new Exception("同一来源关联异常");
    var installed = catalog.Install(release, null, release.Original);
    Console.WriteLine($"PASS 下载并校验 {installed.Document.Outline().Count()} 节点");
    library.Load();
    git = new GiteeDirectory(new GiteeRepository(resolver, local));
    subscriptions = new Subscriptions(resolver, store, library, git);
    directory = new RecommendedCourses(git, store, subscriptions);
    directory.Load();
    await directory.Check(default);
    if (directory.Rows().Single(r => r.Entry != null).Entry!.Key != installed.Key ||
        directory.Rows().Any(r => r.Changed)) throw new Exception("已安装状态异常");
    var row = subscriptions.Entries.Single();
    await subscriptions.Check(row, false, true, () => true, default);
    if (subscriptions.For(row) is not { Changed: false, Error: null, NeedsFullCheck: false } ||
        row.Modified || row.Key != installed.Key) throw new Exception("重启后订阅状态不符");
    Console.WriteLine("PASS 重新检查，已是最新");
    foreach (var (source, course) in directory.Rows().Where(x => x.Catalog.Address.Contains("/SLMath-")))
    {
        var current = await source.Fetch(course, course.Version, default);
        var entry = source.Install(current, null, current.Original);
        var sites = new Sites([], []);
        var inputs = new InputResolver(sites);
        var localSite = new ManifestDownloads(library, sites, inputs, [new SlmathOverview()]);
        sites.All.Add(localSite.Id, localSite);
        var count = 0;
        // 清单既有播放器地址，也有带录像编号的讲次页。逐条核对实际发布的录像链接。
        var expectedLinks = entry.Document.Outline().Select(p => p.Node.Url)
            .OfType<string>().Where(url => url.StartsWith("https://player.vimeo.com/") ||
                url.StartsWith("https://www.slmath.org/") && url.Contains("/schedules/") && url.Contains("#vimeo-"))
            .ToHashSet();
        var remaining = new HashSet<string>(expectedLinks);
        foreach (var section in entry.Document.Items)
        {
            var request = ManifestDownloads.Request(entry, section, false);
            var selection = new Selection(((ResolvedInput)await inputs.Resolve(request, default)).Catalog);
            selection.Select(selection.Catalog.Scopes.Single(x => x.Label == "综合").Targets);
            await selection.ResolveSelected(default);
            var files = selection.Nodes.Where(n => n.File?.TypeId == "overview").ToArray();
            static int Topics(ManifestNode node) => (node.Id.StartsWith("topic-") && node.Type == "group" ? 1 : 0)
                + (node.Children?.Sum(Topics) ?? 0);
            var expected = Topics(section);
            if (expected == 0 || selection.Plan(temp.FullName).Count != expected || files.Length != expected)
                throw new Exception("综合资料数量不符");
            foreach (var node in files)
            {
                var file = node.File!;
                var info = await localSite.Inspect(file, new(), default);
                var text = (await localSite.Preview(file, new(), default))!.Text!;
                var path = local.Location($"overview-{count++}.md");
                await localSite.Download(new(file.Reference, path, new()), temp.FullName, false, new Progress<Transfer>(), default);
                var videos = System.Text.RegularExpressions.Regex.Matches(text, @"\]\(<([^>]+)>\)")
                    .Select(m => m.Groups[1].Value).Where(expectedLinks.Contains).ToArray();
                if (new FileInfo(path).Length != info.Bytes || File.ReadAllText(path) != text ||
                    videos.Length == 0 || !text.Contains("/schedules/"))
                    throw new Exception($"{current.Original.Id} 第 {count} 份综合资料与清单不符");
                remaining.ExceptWith(videos);
            }
        }
        if (remaining.Count > 0) throw new Exception($"综合资料遗漏 {remaining.Count} 个录像链接");
        Console.WriteLine($"PASS {current.Original.Id} 独立安装，预览和生成 {count} 份综合资料");
    }
}
finally
{
    foreach (var file in temp.EnumerateFiles("pack-*", SearchOption.AllDirectories)) file.IsReadOnly = false;
    temp.Delete(true);
}
