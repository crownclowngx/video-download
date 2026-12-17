#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using VideoDownload.Core;
using VideoDownload.Providers.Bilibili;

// 独立合集按页展开。预热后测量首屏、全选补齐与预览，校验每次产生相同的稳定引用。
var source = "https://space.bilibili.com/88/lists/37?type=season";
for (var run = 0; run < 4; run++)
{
    var handler = new Pages();
    using var api = new BiliApi(handler);
    var catalog = new BiliCatalog(api);
    var clock = Stopwatch.StartNew();
    var tree = await catalog.Resolve(source, default);
    var first = clock.Elapsed.TotalMilliseconds;
    if (handler.Requests != 1 || tree.Root.Children.Count != 20)
        throw new Exception("首屏提前加载了其他页");
    var selected = new Selection(tree);
    selected.Enable(new("bili", "subtitle"), false);
    await selected.ResolveSelected(default);
    var plan = selected.Plan(Path.GetTempPath()).Where(p => p.Node.File!.Media).ToList();
    clock.Stop();
    if (plan.Count != 1000 || plan.Select(p => p.Output.File).Distinct().Count() != 1000
        || handler.Requests != 1050 || tree.Root.Children[^1].Id != "v1000")
        throw new Exception($"目录数量或去重异常 {plan.Count} / {handler.Requests}");
    var digest = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(plan.Select(item => item.Output with
    {
        Path = Path.GetRelativePath(Path.GetTempPath(), item.Output.Path)
    })));
    Console.WriteLine($"{run}: 首屏 {first:F2} ms，补全和预览共 {clock.Elapsed.TotalMilliseconds:F2} ms，{handler.Requests} 请求，清单 {Convert.ToHexString(digest)}");
}

sealed class Pages : HttpMessageHandler
{
    public int Requests;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Requests++;
        var uri = request.RequestUri!;
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        string json;
        if (uri.AbsolutePath == "/x/web-interface/view")
        {
            var aid = long.Parse(query["aid"]!);
            json = JsonSerializer.Serialize(new { aid, title = "课程" + aid, pages = new[] { new { cid = aid, duration = 10 } } });
        }
        else if (uri.AbsolutePath.Contains("seasons_archives_list"))
        {
            var page = int.Parse(query["page_num"]!);
            var ids = Enumerable.Range((page - 1) * 20 + 1, 20);
            if (page > 1)
                ids = ids.Prepend((page - 1) * 20);
            json = JsonSerializer.Serialize(new
            {
                archives = ids.Select(aid => new { aid, title = "课程" + aid }),
                page = new { page_num = page, page_size = 20, total = 1000 }
            });
        }
        else
            throw new InvalidOperationException(uri.AbsolutePath);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"code\":0,\"data\":" + json + "}")
        });
    }
}
