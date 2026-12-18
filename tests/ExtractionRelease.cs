#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using VideoDownload.Core;
using VideoDownload.Infrastructure.Extraction;

var installed = (await ExtractionTools.Default(LocalData.Default()).Prepare(default)).WorkingDirectory;
var home = Directory.CreateTempSubdirectory("shiliu-release-");
try
{
    var data = new LocalData(home.FullName);
    var release = new ExtractionRelease(data);
    var tools = ExtractionTools.Default(data);
    using var pipe = new ProcessChannel(tools.Prepare,TimeSpan.FromSeconds(30));
    var client = new MediaExtractor(pipe);
    var baseline = Directory.CreateDirectory(data.Location(Path.Combine("tools","extraction",ExtractionTools.Bundle)));
    var bad = Directory.CreateDirectory(data.Location("bad"));
    foreach (var wheel in Directory.EnumerateFiles(installed,"*.whl"))
    {
        File.Copy(wheel, Path.Combine(baseline.FullName,Path.GetFileName(wheel)));
        File.WriteAllText(Path.Combine(bad.FullName,Path.GetFileName(wheel)), "bad");
    }
    var original = await tools.Prepare(default);
    var untouched = new[] { data.Location("youtube.session"), data.Location("workspace.json") };
    foreach (var path in untouched) File.WriteAllText(path, "synthetic");
    var versions = await client.Probe(default);
    async Task Verify(IMediaExtractor extractor,CancellationToken ct)
    {
        if (await extractor.Probe(ct) != versions) throw new Exception("握手不一致");
    }
    foreach (var fault in new[] { "digest", "protocol", "cancel" })
    {
        using var cancel = new CancellationTokenSource();
        try
        {
            await release.Activate(fault == "digest" ? bad.FullName : installed, (_,_) =>
            {
                if (fault == "protocol") throw new ExtractionException(ExtractionError.Version);
                cancel.Cancel();
                return Task.CompletedTask;
            },cancel.Token);
            throw new Exception("错误安装被接受");
        }
        catch (ExtractionException e) when (e.Error == (fault == "digest" ? ExtractionError.Integrity : ExtractionError.Version)) { }
        catch (OperationCanceledException) when (fault == "cancel") { }
        if (await client.Probe(default) != versions || (await tools.Prepare(default)).WorkingDirectory != baseline.FullName)
            throw new Exception("旧版本损坏");
        Console.WriteLine("PASS 失败保留旧安装 " + fault);
    }
    await release.Activate(installed,Verify,default);
    var active = await tools.Prepare(default);
    if (active.WorkingDirectory == original.WorkingDirectory || original.WorkingDirectory != baseline.FullName
        || !original.ArgumentList.TakeLast(2).All(File.Exists)) throw new Exception("安装未隔离");
    var priorWheel = original.ArgumentList.Last();
    var priorBytes = File.ReadAllBytes(priorWheel);
    File.WriteAllText(priorWheel, "damaged");
    try { await release.Rollback(default); throw new Exception("损坏目标被接受"); }
    catch (ExtractionException error) when (error.Error == ExtractionError.Integrity) { }
    if ((await tools.Prepare(default)).WorkingDirectory != active.WorkingDirectory || await client.Probe(default) != versions)
        throw new Exception("回退失败导致当前安装损坏");
    File.WriteAllBytes(priorWheel, priorBytes);
    Console.WriteLine("PASS 拒绝损坏的回滚目标，保留当前安装");
    await release.Rollback(default);
    if ((await tools.Prepare(default)).WorkingDirectory != original.WorkingDirectory
        || !active.ArgumentList.TakeLast(2).All(File.Exists)) throw new Exception("未保留在途版本");
    Console.WriteLine("PASS 按次固定目录、真实握手、切换和回滚");
    if (untouched.Any(path => File.ReadAllText(path) != "synthetic")) throw new Exception("工具切换污染应用数据");
    Console.WriteLine("PASS 工具切换与账号和任务分离");
}
finally { home.Delete(true); }
