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
    using var source = new GiteeCourses(budget);
    var library = new ManifestLibrary(new ManifestFiles(local));
    var catalog = new Recommendations(source, new PublicationStore(local), library);
    await catalog.Check(default);
    var item = catalog.Index!.Items.Single(i => i.Id == "pirsa-courses");
    Console.WriteLine($"PASS 目录 {item.Version.Revision} {item.Version.Bytes}");
    var commits = await catalog.History(item, default);
    Console.WriteLine($"PASS 历史 {commits.Length}");
    var release = await catalog.Fetch(item, commits.First(), default);
    if (release.Version.ContentId != item.Version.ContentId) throw new Exception("版本不一致");
    var installed = catalog.Install(release, null, release.Original);
    Console.WriteLine($"PASS 下载并校验 {installed.Document.Outline().Count()} 节点");
    library.Load();
    catalog.Load();
    await catalog.Check(default);
    if (catalog.Changed(item) || library.Entries.Single().Modified) throw new Exception("重启后状态不符");
    Console.WriteLine("PASS 重新检查，已是最新");
}
finally { temp.Delete(true); }
