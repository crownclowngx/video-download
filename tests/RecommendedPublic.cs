#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using VideoDownload.Core;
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
    var source = resolver.Open(SubscriptionSources.Featured);
    var library = new ManifestLibrary(new ManifestFiles(local));
    var store = new PublicationStore(local);
    var catalog = new Recommendations(source, store, library,
        new("pirsa-courses", "PIRSA", "Perimeter Institute", ""));
    await catalog.Check(default);
    var item = catalog.Index!.Items.Single(i => i.Id == "pirsa-courses");
    Console.WriteLine($"PASS 目录 {item.Version.Revision} {item.Version.Bytes}");
    var commits = await catalog.History(item, default);
    Console.WriteLine($"PASS 历史 {commits.Length}");
    var release = await catalog.Fetch(item, commits.First(), default);
    if (release.Version.ContentId != item.Version.ContentId) throw new Exception("版本不一致");
    var subscriptions = new Subscriptions(resolver, store, library, catalog);
    var shared = subscriptions.Open(SubscriptionSources.Featured.Replace("/blob/", "/raw/"));
    if (!ReferenceEquals(shared, catalog)) throw new Exception("同一来源关联异常");
    var installed = subscriptions.Subscribe(shared, release, new());
    Console.WriteLine($"PASS 下载并校验 {installed.Document.Outline().Count()} 节点");
    library.Load();
    subscriptions = new Subscriptions(resolver, store, library, catalog);
    var row = subscriptions.Entries.Single();
    await subscriptions.Check(row, false, true, () => true, default);
    if (subscriptions.For(row) is not { Changed: false, Error: null, NeedsFullCheck: false } ||
        row.Modified || row.Key != installed.Key) throw new Exception("重启后订阅状态不符");
    Console.WriteLine("PASS 重新检查，已是最新");
}
finally { temp.Delete(true); }
