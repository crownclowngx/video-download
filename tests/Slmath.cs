#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using VideoDownload.Core;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Providers.Slmath;

var temp = Directory.CreateTempSubdirectory("shiliu-slmath-test-");
try
{
    var data = new LocalData(temp.FullName);
    var workspace = new Workspace(new WorkspaceFile(data), new OutputStorage());
    var pages = new Fixture();
    using var site = new SlmathSite(new Bandwidth(), new MediaTools(data, workspace.Preferences), workspace.Storage, pages, new Fixture());
    const string input = "https://www.slmath.org/workshops/10/schedules/20#vimeo-30";
    var file = site.DescribeFile(input)!;
    Check(file.Key == "workshops/10/schedules/20#vimeo-30" && pages.Calls == 0 && file.DeferSample && file.InspectOnDownload,
        "清单离线绑定活动、讲次和录像编号，推迟样本与逐讲核对");
    Check(new[] { input + "?h=value", input.Replace(".org/", ".org.example/"), input.Replace("20#", "../#"),
        "https://player.vimeo.com/video/30?h=fixture", input.Split('#')[0] }.All(x => !site.Matches(x)),
        "不接管外站、裸讲次、播放器或带访问参数的地址");
    var sites = new Sites([site], [], new InputRouting(WebInputs.Candidates));
    var resolver = new InputResolver(sites);
    var catalog = ((ResolvedInput)await resolver.Resolve(resolver.Prepare(input).Single(), default)).Catalog;
    Check(catalog.Source == input && catalog.Root.File!.Reference == file.Reference,
        "从入口重开仍对应同一份录像");
    var options = new Selection(catalog).For(catalog.Root);
    var before = pages.Calls;
    var plan = await Preflight.Check(new Selection(catalog), temp.FullName, sites, workspace, default);
    Check(plan.Ready.Count == 1 && plan.UnknownSizes == 1 && pages.Calls == before, "入队前不重查日程或播放器");
    await site.Inspect(file, options, default);
    Check(pages.Players == 1, "主动核对才访问播放器，支持整数秒与精确清单时长");
    foreach (var fault in new[] { "host", "id", "schedule", "non-vimeo", "disabled", "drm", "duration", "live", "progressive" })
    {
        pages.Fault = fault;
        try { await site.Inspect(file, options, default); }
        catch (InvalidDataException e) when (!e.Message.Contains("fixture"))
        {
            Check(true, "拒绝错误来源或不支持的播放配置 " + fault);
            continue;
        }
        throw new Exception(fault);
    }
}
finally { temp.Delete(true); }

static void Check(bool passed, string name)
{
    if (!passed) throw new Exception(name);
    Console.WriteLine("PASS " + name);
}

sealed class Fixture : HttpMessageHandler
{
    public string Fault = "";
    public int Calls, Players;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls++;
        if (request.Headers.Contains("Cookie")) throw new Exception("不应发送账号会话");
        string text;
        switch (request.RequestUri!.IdnHost)
        {
            case "www.slmath.org":
                var video = """{"playable":true,"video_file_url":"https://player.vimeo.com/video/30?h=fixture"}""";
                if (Fault == "non-vimeo") video = video.Replace("player.vimeo.com", "cdn.example");
                if (Fault == "disabled") video = video.Replace("true", "false");
                var row = """{"id":20,"title":"An example"}""";
                if (Fault == "schedule") row = row.Replace("20", "21");
                text = "{\"workshop_videos\":[{\"ws_schedule\":" + row + ",\"video_file\":" + video + "}]}";
                break;
            case "player.vimeo.com":
                Players++;
                if (request.RequestUri.Query != "?h=fixture") throw new Exception("播放器缺少官网上下文");
                text = """
                    window.playerConfig = {"video":{"id":30,"duration":55,"live_event":null},"request":{"files":{"hls":{"default_cdn":"a","cdns":{"a":{"avc_url":"https://media.vimeocdn.com/master.m3u8"}}}}}};
                    """;
                text = Fault switch
                {
                    "host" => text.Replace("media.vimeocdn.com", "foreign.example"),
                    "id" => text.Replace("30", "31"),
                    "duration" => text.Replace("55", "5"),
                    "live" => text.Replace("null", "{}"),
                    "progressive" => text.Replace("hls", "progressive"),
                    "drm" => text.Replace("master.m3u8", "drm.m3u8"),
                    _ => text
                };
                break;
            case "media.vimeocdn.com":
                text = request.RequestUri.AbsolutePath switch
                {
                    "/master.m3u8" => "#EXTM3U\n#EXT-X-STREAM-INF:RESOLUTION=640x480,CODECS=\"avc1.42,mp4a.40.2\"\nchild.m3u8",
                    "/child.m3u8" => "#EXTM3U\n#EXTINF:55.74,\npart.ts\n#EXT-X-ENDLIST",
                    "/drm.m3u8" => "#EXTM3U\n#EXT-X-SESSION-KEY:METHOD=AES-128\n#EXT-X-ENDLIST",
                    _ => throw new Exception()
                };
                break;
            default: throw new Exception("意外外连");
        }
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(text) });
    }
}
