#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using VideoDownload.Core;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Providers.YouTube;

// MIT OpenCourseWare 公开上传列表。仅 --sample 以已授权账号做预检并读取首个视频块。
if (args is not (["--public"] or ["--signed"] or ["--sample"] or ["--public-item", _]))
    throw new Exception("需指定 --public、--signed、--sample 或 --public-item 视频编号");
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(4));
var ct = stop.Token;
var data = LocalData.Default();
using var channel = new ProcessChannel(ExtractionTools.Default(data).Prepare,TimeSpan.FromSeconds(60));
using var login = args[0] is "--signed" or "--sample" ? new YouTubeLogin(data,channel) : null;
using var account = login == null ? null : new YouTubeAccount(login);
if (account != null && !await account.Validate(ct)) throw new Exception("需要有效登录");
var temp = Directory.CreateTempSubdirectory("shiliu-yt-list-");
try
{
    var local = new LocalData(temp.FullName);
    var workspace = new Workspace(new WorkspaceFile(local), new OutputStorage());
    workspace.Data.MediaToolDirectory = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR") ?? data.Location("tools/8.1.2");
    using var transfer = YouTubeTransfer.Create(new Bandwidth());
    var site = new YouTubeSite(new MediaExtractor(channel), transfer,
        new MediaTools(local,workspace.Preferences), workspace.Storage, account, playlists: true);
    if (args is ["--public-item", var id])
    {
        var video = site.DescribeFile("https://www.youtube.com/watch?v=" + id)
            ?? throw new Exception("只接受单条视频编号");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var result = await new Sites([site], []).Inspect(video, video.Profile!.Defaults, ct);
            Console.WriteLine($"访客核对 {result.Access} {result.Message} 耗时 {watch.ElapsedMilliseconds} ms");
            if (result.Access != Access.Allowed) Environment.ExitCode = 1;
        }
        catch (SitePauseRequired e)
        {
            Console.WriteLine($"暂停：{e.Message} 耗时 {watch.ElapsedMilliseconds} ms");
            Environment.ExitCode = 1;
        }
        return;
    }
    const string key = "UUEBb1b_L6zDS3xTUrIALZOw";
    var root = (await site.Resolve("https://www.youtube.com/playlist?list=" + key,ct)).Root;
    if (root.Children.Count != 99 || !root.HasMore) throw new Exception("首页不符合预期");
    await root.Expand(ct);
    if (root.Children.Count != 198 || !root.HasMore) throw new Exception("续页不符合预期");
    Console.WriteLine("PASS 真实公开列表首页、跨页及第 199 项探测");
    var target = root.Children[104].File!.Reference;
    var current = await site.Resolve("https://www.youtube.com/watch?v=" + target.Key[9..]
        + "&list=" + key + "&index=105",ct);
    var plan = new Selection(current).Plan(temp.FullName).Single();
    if (plan.Node.Number != "105" || plan.Output.File != target || account != null && !await account.Validate(ct))
        throw new Exception("跨页定位不符或身份失效");
    Console.WriteLine("PASS 列表第 105 项重开、单目标与原序号");
    if (args is ["--sample"])
    {
        var checkedPlan = await Preflight.Check(new Selection(current), temp.FullName, new Sites([site],[account!]), workspace, ct);
        if (checkedPlan.Ready.Count != 1 || checkedPlan.Problems.Count != 0
            || checkedPlan.Ready[0].Output.File != target)
            throw new Exception("列表指定项未通过本地预检");
        Console.WriteLine("PASS 指定项本地预检，执行时核对独立播放轨");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = new FirstRead(limit);
        var output = checkedPlan.Ready.Single().Output with { Path = local.Location("probe.mp4") };
        try
        {
            await site.Download(output,temp.FullName,false,first,limit.Token);
            throw new Exception("首块后未按预期停止");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && first.Bytes is > 0 and <= 65536
            && !File.Exists(output.Path))
        {
            Console.WriteLine($"PASS 播放轨 206 范围核对后读取 {first.Bytes} 字节，已主动取消，无成品");
        }
    }
}
finally { temp.Delete(true); }

sealed class FirstRead(CancellationTokenSource limit) : IProgress<Transfer>
{
    public long Bytes { get; private set; }
    public void Report(Transfer value)
    {
        if (value.Recovery != Recovery.Bytes || value.Received <= 0) return;
        Bytes = value.Received;
        limit.Cancel();
    }
}
