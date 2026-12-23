#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Extraction;

var tools = ExtractionTools.Default(LocalData.Default());
using var channel = new ProcessChannel(tools.Prepare, TimeSpan.FromSeconds(60));
var extractor = new MediaExtractor(channel);
var source = new ExtractionScope("Youtube", [
    "https://www.youtube.com/watch", "https://www.youtube.com/youtubei/",
    "https://www.youtube.com/s/player/", "https://www.youtube.com/iframe_api",
    "https://www.youtube.com/tv", "https://manifest.googlevideo.com/api/manifest/"
]) { UseLocalSystemProxy = true, AllowScriptRuntime = true };
var page = new Uri("https://www.youtube.com/watch?v=DTi8wZ1a1TA");
if (args.Contains("--probe") || args.Contains("--public"))
{
    Console.WriteLine($"PASS 工具握手 {await extractor.Probe(default)}");
    if (args.Contains("--public"))
    {
        var item = await extractor.Item(source, page, default);
        Check(item.Id == "DTi8wZ1a1TA" && item.Tracks.Any(t => t.Video.StartsWith("avc1.") && t.Audio == "none")
            && item.Tracks.Any(t => t.Audio.StartsWith("mp4a.") && t.Video == "none"),
            $"公开测试片仅解析，返回 {item.Tracks.Length} 个候选，包含独立 H.264 与 AAC");
    }
    return;
}

static void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine($"PASS {name}");
}

static async Task Reject(Func<Task> action, ExtractionError error)
{
    try { await action(); }
    catch (ExtractionException e) when (e.Error == error)
    {
        Check(!e.ToString().Contains("private-value"), $"拒绝 {error} 且诊断不含原始数据");
        return;
    }
    throw new Exception($"未拒绝 {error}");
}

var fake = new Reply();
var service = new MediaExtractor(fake);
foreach (var code in new[] { "password", "embedding", "team", "challenge", "restricted" })
{
    fake.Payload = JsonSerializer.Serialize(new { version = 1, op = "item", error = code });
    await Reject(() => service.Item(source,page,default), Enum.Parse<ExtractionError>(code,true));
}
fake.Payload = """{"version":1,"op":"page","data":{"title":"课程","items":[{"id":"n1","title":"讲义"}],"next":1,"future":true}}""";
var first = await service.Page(source, page, 0, 1, default);
Check(first.Title == "课程" && first.Items.Single().Title == "讲义" && first.Next == 1, "目录原名、条目标题、续页与额外字段");
fake.Payload = """{"version":1,"op":"page","data":{"items":[{"id":"n2","title":null},{"id":"n3"},{"id":"n4","title":" "}],"next":4}}""";
var more = await service.Page(source, page, 1, 3, default);
Check(more.Items.Select(i => i.Id).SequenceEqual(["n2","n3","n4"]) && more.Next == 4,
    "续页的空标题和缺失标题不改变条目顺序与游标");
fake.Payload = """{"version":1,"op":"page","data":{"items":[{"id":"","title":"讲义"}]}}""";
await Reject(() => service.Page(source, page, 1, 1, default), ExtractionError.InvalidData);
fake.Payload = JsonSerializer.Serialize(new { version = 1, op = "page",
    data = new { items = new[] { new { id = "n2", title = new string('x', 4097) } } } });
await Reject(() => service.Page(source, page, 1, 1, default), ExtractionError.InvalidData);
fake.Payload = """{"version":1,"op":"page","data":{"items":[],"next":1}}""";
await Reject(() => service.Page(source, page, 1, 1, default), ExtractionError.InvalidData);
await Reject(() => service.Page(source, page, 1, 101, default), ExtractionError.Limit);
await Reject(() => service.Item(source, new Uri("https://www.youtube.com.evil.example/watch"), default),
    ExtractionError.Blocked);
await Reject(() => service.Item(source, new Uri("https://www.youtube.com/watch-other"), default),
    ExtractionError.Blocked);
fake.Payload = """{"version":1,"op":"item","data":{"id":"one","title":"title","state":"not_live","tracks":[{"address":"https://cdn.example/temp?token=private-value","video":"avc1","audio":"none","protocol":"https","protected":false}]}}""";
var single = await service.Item(source, page, default);
Check(single.Tracks.Single().Video == "avc1" && !single.ToString().Contains("private-value"), "临时轨道只通过结构化结果返回");
foreach (var value in new[] { "not json", "{}", """{"version":1,"op":"item","data":{}}""",
    fake.Payload.Replace("https://cdn.example", "file:///etc"), fake.Payload.Replace("\"protected\":false", "\"other\":true") })
{
    fake.Payload = value;
    await Reject(() => service.Item(source, page, default), ExtractionError.InvalidData);
}
fake.Payload = """{"version":2,"op":"item"}""";
await Reject(() => service.Item(source, page, default), ExtractionError.Version);
var temp = Directory.CreateTempSubdirectory("shiliu-extraction-");
try
{
    var python = Environment.ProcessPath!;
    var missing = new ExtractionTools(temp.FullName, python, python);
    await Reject(() => missing.Prepare(default), ExtractionError.Missing);
    await File.WriteAllTextAsync(Path.Combine(temp.FullName, $"yt_dlp-{ExtractionTools.Resolver}-py3-none-any.whl"), "bad");
    await Reject(() => missing.Prepare(default), ExtractionError.Integrity);

    ProcessChannel Child(string code, int seconds = 5) => new(ct =>
        Task.FromResult(new ProcessStartInfo("python") { WorkingDirectory = temp.FullName,
            ArgumentList = { "-I", "-B", "-S", "-c", "import sys,time; sys.stdin.buffer.read(); " + code } }),
        TimeSpan.FromSeconds(seconds));
    async Task Bad(string code, ExtractionError error, int seconds = 5)
    {
        using var pipe = Child(code, seconds);
        await Reject(() => new MediaExtractor(pipe).Probe(default), error);
    }
    await Bad("sys.stdout.buffer.write(bytes([255]))", ExtractionError.InvalidData);
    await Bad("sys.stderr.write('private-value'); sys.exit(5)", ExtractionError.Failed);
    await Bad("sys.stdout.buffer.write(b'x'*3000000)", ExtractionError.Limit);
    await Bad("sys.stderr.buffer.write(b'x'*200000)", ExtractionError.Limit);
    await Bad("time.sleep(20)", ExtractionError.Timeout, 1);
    using var slow = Child("time.sleep(20)");
    using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
    try { await new MediaExtractor(slow).Probe(stop.Token); throw new Exception("未取消"); }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { Console.WriteLine("PASS 取消进程"); }
    Check(!temp.EnumerateFiles().Skip(1).Any(), "临时工具目录没有旁路输出");
}
finally { temp.Delete(true); }

sealed class Reply : IExtractionChannel
{
    public string Payload = "";
    public Task<byte[]> Exchange(byte[] request, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(request);
        if (doc.RootElement.GetProperty("version").GetInt32() != 1)
            throw new Exception("协议版本");
        return Task.FromResult(Encoding.UTF8.GetBytes(Payload));
    }
}
