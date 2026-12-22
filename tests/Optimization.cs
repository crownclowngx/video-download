#:project ../src/VideoDownload/VideoDownload.csproj
#:package Avalonia.Headless@12.1.6
#:property PublishAot=false
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VideoDownload;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Infrastructure.Video2X;
using VideoDownload.Optimization;
using System.Diagnostics;
using System.Reflection;

AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
var dir=Directory.CreateTempSubdirectory("shiliu-optimization-").FullName;
var local=new LocalData(dir);
var ws=new Workspace(new WorkspaceFile(local),new OutputStorage());
ws.Data.Directory=@"D:\学习";
ws.Data.MediaToolDirectory=Environment.GetEnvironmentVariable("SHILIU_FFMPEG");
var tools=new MediaTools(local,ws.Preferences);
var engine=new CpuFixture(tools.CurrentDirectory);
var processor=new ClipProcessor(engine,tools);
var store=new OptimizationStore(local);
var service=new OptimizationQueue(processor,store);
var sites=new Sites([],[]);
var temp=new TemporaryCleanup(ws,new TemporaryDirectory());
var queue=new DownloadQueue(sites,ws,temp);
var window=new MainWindow(sites,queue,ws,tools,new InputResolver(sites),new Bandwidth(),temp,
    new VideoDownload.Manifests.ManifestLibrary(new ManifestFiles(local)),optimizations:service);
void Spin(int ms=120)
{
    var t=Stopwatch.StartNew();
    do { Dispatcher.UIThread.RunJobs();Thread.Sleep(5); }while(t.ElapsedMilliseconds<ms);
}
void Until(Func<bool> cond)
{
    var t=Stopwatch.StartNew();
    while(!cond() && t.Elapsed.TotalSeconds<25) Spin(25);
    if(!cond())throw new Exception("等待超时 "+string.Join(" ",Controls<TextBlock>().Select(t=>t.Text)));
}
IEnumerable<T> Controls<T>() where T:Control => window.GetVisualDescendants().OfType<T>().Where(t=>t.IsEffectivelyVisible);
bool Has(string s)=>Controls<TextBlock>().Any(x=>x.Text?.Contains(s)==true);
void Click(string name)
{
    Spin(70);
    var b=Controls<Button>().FirstOrDefault(t=>AutomationProperties.GetName(t)==name&&t.IsEffectivelyEnabled)
        ??throw new Exception("缺少按钮 "+name+" "+string.Join(" ",Controls<TextBlock>().Select(t=>t.Text)));
    b.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    Spin();
}
void Check(bool ok,string s)
{
    if(!ok)throw new Exception(s);
    Console.WriteLine("PASS "+s);
}
void Capture(string name)
{
    if(Environment.GetEnvironmentVariable("SHILIU_SCREENS") is not {} folder)return;
    foreach(var text in Controls<TextBlock>().Where(b=>b.Text?.Contains(dir)==true))text.Text=text.Text!.Replace(dir,@"D:\学习");
    Spin(220);
    using var frame=window.CaptureRenderedFrame()!;
    frame.Save(Path.Combine(folder,name+".png"),Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
}
void Load(string path)
{
    var t=(Task)typeof(MainWindow).GetMethod("LoadClips",BindingFlags.Instance|BindingFlags.NonPublic)!
        .Invoke(window,[new[]{path}])!;
    Until(()=>t.IsCompleted);
    t.GetAwaiter().GetResult();
    Spin();
}
try
{
    var sample=Directory.CreateDirectory(Path.Combine(dir,"高等数学","第一章","极限")).FullName;
    var file=Path.Combine(sample,"第一讲 公式.mp4");
    engine.Run(["-f","lavfi","-i","color=c=0x143531:s=320x180:r=15:d=2","-f","lavfi","-i","sine=duration=2","-vf",@"drawtext=fontfile='C\:/Windows/Fonts/arial.ttf':text='Calculus   f(x) = x² + 2x - 3':fontcolor=white:fontsize=16:x=28:y=54,drawbox=x=30:y=102:w=260:h=2:color=yellow:t=fill","-c:v","libx264","-c:a","aac",file]);
    var root=Path.Combine(dir,"高等数学");
    for(int i=2;i<=7;i++)File.Copy(file,Path.Combine(sample,$"第{i}讲.mp4"));
    var copy=File.ReadAllBytes(file);
    window.Show();
    Spin();
    Click("工具");
    Check(Has("添加视频开始优化"),"工具首页");
    Capture("optimization-empty");
    Load(root);
    Click("仅选择低于 720p 的视频");
    Check(Has("已选 7 个视频"),"真实探测目录和递归勾选");
    Click("第一讲 公式.mp4");
    Check(Has("已选 6 个视频"),"单节取消和目录半选");
    Click("第一讲 公式.mp4");
    Click("资源库");
    Click("工具");
    Check(Has("已选 7 个视频"),"跨页草稿");
    Capture("optimization-picker");
    Click("试优化 10 秒");
    Until(()=>Has("原片 320"));
    Click("开始试优化");
    Until(()=>Has("试优化对比"));
    Click("播放");
    Click("放大细节");
    Capture("optimization-compare");
    Click("使用当前参数");
    Check(service.Batches.Count==0,"预览不提交，短片同步对比");
    window.Width=900;window.Height=640;
    Click("切换主题");
    Capture("optimization-compact");
    Click("加入优化队列");
    Until(()=>Has("核对优化清单"));
    Click("确认加入");
    Capture("optimization-queue");
    Until(()=>service.Idle);
    var batch=service.Batches.Single();
    Console.WriteLine(batch.Files.First().Failure);
    Check(batch.State()==ClipState.Finished && File.ReadAllBytes(file).SequenceEqual(copy),"保留原件和音频，校验成品");
    var clip=batch.Files[0].Input;
    var plan=Planning.Prepare(root,[clip],new Recipe(),[],false,out int conflicts);
    Check(conflicts==1 && plan.Single().Target.EndsWith("(2).mp4"),"冲突编号");
    Check(Planning.Prepare(root,[clip],new Recipe(),[],true,out _).Count==0,"冲突跳过");
    var first=batch.Files[0];
    first.State=ClipState.Running;
    store.Save([batch]);
    var recovered=new OptimizationQueue(processor,store);
    var resumed=recovered.Batches.Single();
    Check(resumed.Files[0].State==ClipState.Interrupted && resumed.Files.Skip(1).All(f=>f.State==ClipState.Finished),"重启恢复仅中断项");
    recovered.Retry(resumed);
    Until(()=>recovered.Idle);
    Check(resumed.State()==ClipState.Finished,"认领已移动的验证成品");
    var cancelBatch=new Batch("中断",new Recipe(),"test",plan);
    engine.Block=true;
    service.Add(cancelBatch);
    Until(()=>engine.Entered);
    service.Remove(cancelBatch);
    Until(()=>service.Idle);
    Check(cancelBatch.Files.Single().State==ClipState.Interrupted && !File.Exists(plan.Single().Target),"取消进程不发布暂存");
    engine.Block=false;
    var fail=plan.Single();
    var changed=new Batch("变化复核",new Recipe(),"test",[fail]);
    store.Save([changed]);
    File.AppendAllText(clip.Source,"change");
    var changedQueue=new OptimizationQueue(processor,store);
    changedQueue.Pump();Until(()=>changedQueue.Idle);
    Check(changedQueue.Batches[0].State()==ClipState.Failed&&!File.Exists(fail.Target),"复核源变化，拒绝发布");
    var longer=Path.Combine(dir,"录屏 12秒.mp4");
    engine.Run(["-f","lavfi","-i","testsrc2=s=320x180:r=15:d=12","-c:v","libx264",longer]);
    var scanned=processor.Scan([longer],new Progress<string>(),default);
    Until(()=>scanned.IsCompleted);
    var complete=processor.Compare(scanned.GetAwaiter().GetResult().Files.Single(),new Recipe(),2,new Progress<Reading>(),default);
    Until(()=>complete.IsCompleted);
    using(var pair=complete.GetAwaiter().GetResult())
        Check(pair.Frames==100 && File.Exists(pair.Frame(99)),"非零起点真实截取 10 秒并对齐 100 帧预览");
    Check(!Directory.Exists(complete.Result.Folder),"预览目录已释放");
    Check(EngineHost.DeviceIndex(new Engine("","",["0. 集成","1. 独显 · 独显"]),new Recipe())==1,"优先选择独显");
    if(Environment.GetEnvironmentVariable("SHILIU_VIDEO2X") is {} path)
    {
        var host=new EngineHost(local);
        var probe=host.Inspect(path,CancellationToken.None);
        Until(()=>probe.IsCompleted);
        Check(probe.GetAwaiter().GetResult().Devices.Length>0,"真实命令行版 Vulkan 枚举，不运行 GPU 作业");
        var select=host.Select(path,default);
        Until(()=>select.IsCompleted);select.GetAwaiter().GetResult();
        foreach(var mode in Enum.GetValues<Preset>())
        {
            var key=host.Fingerprint(new Recipe(mode,mode==Preset.Camera?4:2),default);
            Until(()=>key.IsCompleted);
            Check(key.GetAwaiter().GetResult().Length>100,"检查工具与模型 "+mode);
        }
    }
}
finally
{
    window.Close();Spin();
    Directory.Delete(dir,true);
}

sealed class CpuFixture(string directory):IVideoEngine
{
    public bool Block,Entered;
    public string DirectoryPath=>directory;
    public Task<Engine> Inspect(string? path,CancellationToken ct)=>Task.FromResult(new Engine(directory,"test",["0. 测试设备"]));
    public Task Select(string path,CancellationToken ct)=>Task.CompletedTask;
    public Task<string> Fingerprint(Recipe r,CancellationToken ct)=>Task.FromResult("test");
    public void Run(string[] args)
    {
        var info=new ProcessStartInfo(Path.Combine(directory,"ffmpeg.exe")){UseShellExecute=false,CreateNoWindow=true};
        foreach(var arg in new[]{"-nostdin","-v","error"}.Concat(args))info.ArgumentList.Add(arg);
        using var p=Process.Start(info)!;
        p.WaitForExit();
        if(p.ExitCode!=0)throw new IOException("测试 FFmpeg 失败");
    }
    public async Task<double> Encode(Engine e,Recipe recipe,string input,string output,IProgress<Reading> progress,CancellationToken ct)
    {
        if(Block){ Entered=true;await Task.Delay(Timeout.Infinite,ct); }
        progress.Report(new("优化中",.5,15));
        await Task.Run(()=>Run(["-i",input,"-vf","scale=640:360","-an","-c:v","libx264",output]),ct);
        return 15;
    }
}
