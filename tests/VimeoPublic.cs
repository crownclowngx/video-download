#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using VideoDownload.Core;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Providers.Vimeo;

// Blender 开放电影。仅固定公开页，访客身份，无队列，无成品。每个链接独立报告。
if (args is not ["--sample"]) throw new Exception("需指定 --sample");
var temp = Directory.CreateTempSubdirectory("shiliu-vimeo-sample-");
try
{
    var local = new LocalData(temp.FullName);
    var workspace = new Workspace(new WorkspaceFile(local), new OutputStorage());
    workspace.Data.MediaToolDirectory = Environment.GetEnvironmentVariable("SHILIU_FFMPEG_DIR")
        ?? LocalData.Default().Location("tools/8.1.2");
    using var channel = new ProcessChannel(ExtractionTools.Default(LocalData.Default()).Prepare, TimeSpan.FromSeconds(45));
    var resolver = new MediaExtractor(channel);
    Console.WriteLine(await resolver.Probe(default));
    foreach (var id in new[] { "1084537", "19934655", "1132937" })
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = limit.Token;
        var budget = new Bandwidth();
        using var transfer = new VimeoTransfer(budget,new FirstSegment(budget));
        var site = new VimeoSite(new Guest(resolver),transfer,new MediaTools(local,workspace.Preferences),workspace.Storage);
        string stage = "解析";
        try
        {
            var catalog = await site.Resolve("https://vimeo.com/" + id,token);
            stage = "清单预检";
            var checks = await Preflight.Check(new Selection(catalog),temp.FullName,new Sites([site],[]),workspace,token);
            if (checks.Ready.Count != 1 || checks.Problems.Count != 0) throw new InvalidDataException();
            var dir = Directory.CreateDirectory(local.Location(id)).FullName;
            stage = "读取";
            try
            {
                await site.Download(checks.Ready.Single().Output with { Path=Path.Combine(dir,"probe.mp4") },
                    dir,false,new Progress<Transfer>(),token);
                throw new Exception("未按计划停止");
            }
            catch (FirstRead sample)
            {
                Console.WriteLine($"PASS {id} 已读取首段 {sample.Bytes} 字节");
            }
        }
        catch (Exception e)
        {
            var reason = e switch
            {
                ExtractionException error => error.Error.ToString(),
                InvalidOperationException when e.Message.StartsWith("Vimeo 访客") => "访客无法继续，当前解析入口需要账号",
                _ => e.GetType().Name
            };
            Console.WriteLine($"STOP {id} {stage} {reason}");
            Environment.ExitCode = 2;
        }
    }
}
finally { temp.Delete(true); }

// 仅测试中沿用本机已配置的回环代理。正式站点和元数据路径范围保持不变。
sealed class Guest(IMediaExtractor inner) : IMediaExtractor
{
    public Task<ToolVersions> Probe(CancellationToken ct) => inner.Probe(ct);
    public Task<PlaybackItem> Item(ExtractionScope scope, Uri page, CancellationToken ct) =>
        inner.Item(scope with { UseLocalSystemProxy = true },page,ct);
    public Task<MediaPage> Page(ExtractionScope scope, Uri page, int offset, int count, CancellationToken ct) =>
        throw new NotSupportedException();
}

sealed class FirstRead(int bytes) : Exception
{
    public int Bytes => bytes;
}
sealed class FirstSegment(ITransferBudget budget) : DelegatingHandler(new PublicMediaHandler())
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        var response = await base.SendAsync(request,ct);
        if (!response.IsSuccessStatusCode || Path.GetExtension(request.RequestUri!.AbsolutePath) is ".m3u8" or ".mpd")
            return response;
        using (response)
        {
            using var body = await response.Content.ReadAsStreamAsync(ct);
            byte[] prefix = new byte[1024];
            int n = await body.ReadAtLeastAsync(prefix,377,false,ct);
            await budget.Wait(n,ct);
            if (n < 12 || !(prefix.AsSpan(4,4).SequenceEqual("ftyp"u8)
                || n >= 377 && prefix[0] == 0x47 && prefix[188] == 0x47 && prefix[376] == 0x47))
                throw new InvalidDataException();
            throw new FirstRead(n);
        }
    }
}
