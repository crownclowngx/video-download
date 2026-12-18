#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using VideoDownload.Core;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Providers.YouTube;

// MIT OpenCourseWare 公开上传列表。只读取摘要，不取媒体或打印条目。
if (args is not (["--public"] or ["--signed"])) throw new Exception("需指定 --public 或 --signed");
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(4));
var ct = stop.Token;
var data = LocalData.Default();
using var channel = new ProcessChannel(ExtractionTools.Default(data).Prepare,TimeSpan.FromSeconds(60));
using var login = args[0] == "--signed" ? new YouTubeLogin(data,channel) : null;
using var account = login == null ? null : new YouTubeAccount(login);
if (account != null && !await account.Validate(ct)) throw new Exception("需要有效登录");
var temp = Directory.CreateTempSubdirectory("shiliu-yt-list-");
try
{
    var local = new LocalData(temp.FullName);
    using var transfer = YouTubeTransfer.Create(new Bandwidth());
    var site = new YouTubeSite(new MediaExtractor(channel), transfer,
        new MediaTools(local,new Workspace(local)), account, playlists: true);
    const string key = "UUEBb1b_L6zDS3xTUrIALZOw";
    var root = (await site.Resolve("https://www.youtube.com/playlist?list=" + key,ct)).Root;
    if (root.Children.Count != 50 || !root.HasMore) throw new Exception("首页不符合预期");
    await root.Expand(ct);
    if (root.Children.Count != 100 || !root.HasMore) throw new Exception("续页不符合预期");
    Console.WriteLine("PASS 真实公开列表首页、跨页及第 101 项探测");
    var target = root.Children[54].File!.Reference;
    var current = await site.Resolve("https://www.youtube.com/watch?v=" + target.Key[9..]
        + "&list=" + key + "&index=55",ct);
    var plan = new Selection(current).Plan(temp.FullName).Single();
    if (plan.Node.Number != "055" || plan.Output.File != target || account != null && !await account.Validate(ct))
        throw new Exception("跨页定位不符或身份失效");
    Console.WriteLine("PASS 列表第 55 项重开、单目标与原序号");
}
finally { temp.Delete(true); }
