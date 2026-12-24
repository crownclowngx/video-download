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
var reserved=new OutputReservations();
var ws=new Workspace(new WorkspaceFile(local),new OutputStorage(reserved));
var scratch=new ClipScratch(local);
var storage=new LocalOutputs(ws,reserved,scratch);
ws.Data.Directory=@"D:\学习";
ws.Data.MediaToolDirectory=Environment.GetEnvironmentVariable("SHILIU_FFMPEG");
var tools=new MediaTools(local,ws.Preferences);
var engine=new CpuFixture(tools.CurrentDirectory);
var processor=new ClipProcessor(engine,tools,scratch);
var store=new OptimizationStore(local);
var service=new OptimizationQueue(processor,store,storage);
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
    engine.Installed=false;
    window.Show();
    Spin();
    Click("工具");
    Check(Has("安装 Video2X 组件") && Has("导入安装包") && Has("选择已有目录") &&
        !Has("添加文件夹") && engine.Inspections==0,"未装组件只展示引导，不启动设备检查");
    Capture("optimization-install");
    window.Width=900;window.Height=640;
    Click("切换主题");
    Capture("optimization-install-compact");
    Click("重新检测");
    Until(()=>Has("未安装测试组件"));
    Check(!Has("添加文件夹"),"检查失败仍可安装");
    engine.Installed=true;
    Click("重新检测");
    Until(()=>Has("添加视频开始优化"));
    window.Width=1280;window.Height=850;
    Click("切换主题");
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
    Until(()=>Has("原分辨率裁切"));
    Check(Has("预计成品"),"切换细节实际抽取无损裁切与体积估计");
    Capture("optimization-compare");
    Click("使用当前参数");
    Check(service.Batches.Count==0,"预览不提交，短片同步对比");
    window.Width=900;window.Height=640;
    Click("切换主题");
    Capture("optimization-compact");
    Click("加入优化队列");
    Until(()=>Has("核对优化清单"));
    Check(Has("含队列、暂存及余量") && Has("可用"),"确认时展示每卷可用空间和峰值");
    Click("确认加入");
    Capture("optimization-queue");
    Until(()=>service.Idle);
    var batch=service.Batches.Single();
    Console.WriteLine(batch.Files.First().Failure);
    Check(batch.State()==ClipState.Finished && File.ReadAllBytes(file).SequenceEqual(copy),"保留原件和音频，校验成品");
    engine.Installed=false;
    Click("资源库");
    Click("工具");
    Check(Has("导入安装包") && Has("高等数学") && !Has("添加文件夹"),"组件移走后仍保留可见的任务列表");
    engine.Installed=true;
    Click("重新检测");
    Until(()=>Has("添加文件夹"));
    var clip=batch.Files[0].Input;
    var plan=Planning.Prepare(root,[clip],new Recipe(),storage,[],false,out int conflicts);
    Check(conflicts==1 && plan.Single().Target.EndsWith("(2).mp4"),"冲突编号");
    Check(Planning.Prepare(root,[clip],new Recipe(),storage,[],true,out _).Count==0,"冲突跳过");
    bool Rejected(Action operation)
    {
        try { operation(); return false; }
        catch(Exception ex) when(ex is IOException or EnvironmentFailure) { return true; }
    }
    var tmp=new TemporaryDirectory();
    var record=new TemporaryOutput(Guid.NewGuid(),Path.Combine(dir,"课程.mp4"));
    var hidden=tmp.PathFor(record);
    tmp.Prepare(hidden);
    var privateFile=Path.Combine(Directory.CreateDirectory(Path.Combine(hidden,"tracks")).FullName,"picture.mp4");
    File.Copy(clip.Source,privateFile);
    var bad=clip with {Source=privateFile};
    Scan ScanPath(string p)
    {
        var result=processor.Scan([p],new Progress<string>(),default);
        Until(()=>result.IsCompleted);
        return result.GetAwaiter().GetResult();
    }
    Check(ScanPath(hidden).Files.Count==0 && ScanPath(privateFile).Files.Count==0 &&
        ScanPath(dir).Files.All(f=>!f.Source.Contains(hidden)),"递归、根目录及直接选文件均排除下载暂存");
    Check(Rejected(()=>Planning.Prepare(root,[bad],new Recipe(),storage,[],false,out _)) &&
        Rejected(()=>Planning.Prepare(root,[clip],new Recipe(Location:Destination.Custom,Folder:hidden),storage,[],false,out _)) &&
        Rejected(()=>service.Add(new("越界",new Recipe(),"test",[new(clip,Path.Combine(hidden,"成品.mp4"))]))),
        "规划、指定输出目录和入队均拒绝下载私有路径");
    using(var previewFolder=scratch.Begin())
    {
        var privateResult=Path.Combine(previewFolder.Path,"result.mp4");
        File.Copy(clip.Source,privateResult);
        Check(ScanPath(privateResult).Files.Count==0 && Rejected(()=>storage.Check(privateResult)),
            "预览目录不作为输入和成品目录");
    }
    var target=plan.Single().Target;
    var activeDownload=new Job {Site="docs",Title="课程",Source="book",Directory=dir,
        Files=[new Entry(new Output(new("docs","p1"),target.ToUpperInvariant(),new())) {State=Status.Paused}]};
    ws.Data.Jobs.Add(activeDownload);
    Check(Rejected(()=>service.Add(new("冲突",new Recipe(),"test",plan))) &&
        Planning.Prepare(root,[clip],new Recipe(),storage,service.Occupied(),true,out _).Count==0,
        "界面之外的提交也保护暂停下载，路径忽略大小写");
    var runs=engine.Runs;
    engine.Installed=false;
    var pendingFile=new WorkItem(clip,Path.Combine(dir,"待安装.mp4"));
    var published=new WorkItem(clip,batch.Files[0].Target){Digest=batch.Files[0].Digest};
    store.Save([new("缺少组件",new Recipe(),"test",[pendingFile,published])]);
    var missing=new OptimizationQueue(processor,store,storage);
    missing.Pump();Until(()=>missing.Idle);
    var saved=store.Read().Single();
    Check(engine.Runs==runs && saved.Files[0].State==ClipState.Interrupted && saved.Files[1].State==ClipState.Finished &&
        missing.Reservations.Contains(pendingFile.Target),"缺少组件时保留等待项和占用，按摘要认领已发布文件");
    engine.Installed=true;
    missing.Retry(missing.Batches.Single());Until(()=>missing.Idle);
    Check(engine.Runs==runs+1 && store.Read().Single().State()==ClipState.Finished,"安装后手动重试仅处理未完成项");
    runs=engine.Runs;
    store.Save([new("恢复",new Recipe(),"test",[new(clip,target),new(bad,Path.Combine(dir,"禁止.mp4"))])]);
    var overlap=new OptimizationQueue(processor,store,storage);
    overlap.Pump();Until(()=>overlap.Idle);
    Check(overlap.Batches.Single().Files.All(f=>f.State==ClipState.Failed)&&runs==engine.Runs,"恢复时重新核对下载占用和私有目录");
    ws.Data.Jobs.Remove(activeDownload);
    tmp.Inspect(record,true);
    var snapshot=local.Location("optimization.json");
    var original=File.ReadAllBytes(snapshot);
    OptimizationQueue blocked;
    using(var locked=File.Open(snapshot,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
    {
        blocked=new OptimizationQueue(processor,store,storage);
        blocked.ResumeStorage();
        Check(blocked.Error!=null && blocked.Idle && Rejected(()=>blocked.Add(new("禁止覆盖",new Recipe(),"test",plan))),
            "快照被占用不阻塞启动，禁止空队列覆盖");
    }
    blocked.ResumeStorage();
    Check(blocked.Error==null && blocked.Batches.Count==1 && File.ReadAllBytes(snapshot).SequenceEqual(original),
        "解锁后重读原始任务");
    Check(ws.Storage.Exists(target.ToUpperInvariant()),"下载存储预检可见恢复后的优化占用");
    blocked.Remove(blocked.Batches.Single());
    Check(!ws.Storage.Exists(target),"移除优化任务后立即释放路径");
    Check(Capacity.Peak([100,300])==Capacity.Margin+700 && Capacity.Large(clip with {Width=1920,Height=1080},new Recipe(Scale:4)) &&
        Rejected(()=>Capacity.Check(600,700,"D")),"批量成品、封装峰值、磁盘余量及 8K 风险");
    var sampleStats=new TrialSample(clip,new Recipe(),"test",2,123456,15);
    Check(sampleStats.Matches(clip,new Recipe(),"test") && !sampleStats.Matches(clip,new Recipe(Quality:2),"test") &&
        !sampleStats.Matches(clip with {Width=1920},new Recipe(),"test") &&
        !sampleStats.Matches(clip,new Recipe(),"other"),"试片估算隔离画质、分辨率和设备变更");
    store.Save([new("空间复核",new Recipe(),"test",[new(clip,target){EstimatedBytes=1L<<50},new(clip,Path.Combine(dir,"other.mp4"))])]);
    var noSpace=new OptimizationQueue(processor,store,storage);
    noSpace.Pump(); Until(()=>noSpace.Idle);
    Check(engine.Runs==runs && noSpace.Batches.Single().Files[0].Failure?.Contains("空间不足")==true &&
        noSpace.Batches.Single().Files[1].State==ClipState.Interrupted,"重启处理前按卷复核可用空间并暂停");
    store.Save([]);
    engine.Key="changed";
    var halt=new OptimizationQueue(processor,store,storage);
    var pending=new Batch("驱动变化",new Recipe(),"test",[new(clip,target),new(clip,Path.Combine(dir,"next.mp4"))]);
    halt.Add(pending);
    Until(()=>halt.Idle);
    Check(engine.Runs==runs && pending.Files[0].State==ClipState.Failed &&
        store.Read().Single().Files[1].State==ClipState.Interrupted,"设备变化阻止执行并持久化暂停后续任务");
    engine.Key="test";
    using(var lease=scratch.Begin(dir))
    {
        File.WriteAllBytes(lease.Path,[1]);
        scratch.Recover();
        Check(File.Exists(lease.Path),"回收跳过仍被占用的临时文件");
    }
    var orphan=Guid.NewGuid();
    var owned=Path.Combine(dir,$".shiliu-{orphan:N}.part.mp4");
    var unknown=Path.Combine(dir,$".shiliu-{Guid.NewGuid():N}.part.mp4");
    File.WriteAllText(local.Location($"optimization-temp/{orphan:N}.pending"),System.Text.Json.JsonSerializer.Serialize(dir));
    File.WriteAllBytes(owned,[1]);File.WriteAllBytes(owned+".video.part.mp4",[2]);File.WriteAllBytes(unknown,[3]);
    scratch.Recover();
    Check(!File.Exists(owned)&&!File.Exists(owned+".video.part.mp4")&&File.Exists(unknown),"只回收已登记的两个优化中间文件");
    var first=batch.Files[0];
    first.State=ClipState.Running;
    store.Save([batch]);
    var recovered=new OptimizationQueue(processor,store,storage);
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
    var changedQueue=new OptimizationQueue(processor,store,storage);
    changedQueue.Pump();Until(()=>changedQueue.Idle);
    Check(changedQueue.Batches[0].State()==ClipState.Failed&&!File.Exists(fail.Target),"复核源变化，拒绝发布");
    var longer=Path.Combine(dir,"录屏 12秒.mp4");
    engine.Run(["-f","lavfi","-i","testsrc2=s=320x180:r=15:d=12","-c:v","libx264",longer]);
    var scanned=processor.Scan([longer],new Progress<string>(),default);
    Until(()=>scanned.IsCompleted);
    var complete=processor.Compare(scanned.GetAwaiter().GetResult().Files.Single(),new Recipe(),"test",2,new Progress<Reading>(),default);
    Until(()=>complete.IsCompleted);
    using(var pair=complete.GetAwaiter().GetResult())
        Check(pair.Frames==100 && File.Exists(pair.Frame(99)),"非零起点真实截取 10 秒并对齐 100 帧预览");
    Check(!Directory.Exists(complete.Result.Folder),"预览目录已释放");
    const int crash=unchecked((int)0xc0000409);
    var intel=new Adapter(0,"Intel(R) Arc(TM) 130T GPU",false,"test");
    const string summary="""
        [2026-12-23 09:52:05] [info] Video processed successfully

        ====== Video2X Processing summary ======
        Video file processed: input.mkv
        Total frames processed: 150
        Total time taken: 00:01:11
        Average processing speed: 2.11 FPS
        Output written to: 测试 output.mp4
        """;
    const string summaryTarget="测试 output.mp4";
    Check(EngineHost.CompletedFrames(crash,intel,summary,"input.mkv",summaryTarget)==150 &&
        EngineHost.CompletedFrames(1,intel,summary,"input.mkv",summaryTarget)==null &&
        EngineHost.CompletedFrames(crash,intel with {Name="AMD"},summary,"input.mkv",summaryTarget)==null &&
        EngineHost.CompletedFrames(crash,intel,summary,"input.mkv","other.mp4")==null &&
        EngineHost.CompletedFrames(crash,intel,summary,"other.mkv",summaryTarget)==null &&
        EngineHost.CompletedFrames(crash,intel,summary.Replace("successfully","failed"),"input.mkv",summaryTarget)==null &&
        EngineHost.CompletedFrames(crash,intel,summary.Replace("150","0"),"input.mkv",summaryTarget)==null,
        "仅 Intel 指定退出码、成功摘要与当前输出匹配时才进入复核");
    engine.FramesToVerify=150;
    var recoveredPreview=processor.Compare(scanned.Result.Files.Single(),new Recipe(),"test",2,new Progress<Reading>(),default);
    Until(()=>recoveredPreview.IsCompleted);
    using(var pair=recoveredPreview.GetAwaiter().GetResult())
        Check(pair.Frames==100,"退出异常后逐帧复核输入和输出，保留完整试片");
    engine.TrimAt=149;
    var incomplete=processor.Compare(scanned.Result.Files.Single(),new Recipe(),"test",2,new Progress<Reading>(),default);
    Until(()=>incomplete.IsCompleted);
    Check(incomplete.Exception?.GetBaseException() is EnvironmentFailure,"即使时长误差在容限内也拒绝缺帧试片");
    engine.FramesToVerify=149;
    var shortPreview=processor.Compare(scanned.Result.Files.Single(),new Recipe(),"test",2,new Progress<Reading>(),default);
    Until(()=>shortPreview.IsCompleted);
    Check(shortPreview.Exception?.GetBaseException() is EnvironmentFailure,"FFV1 试片帧数也必须与原始片段一致");
    engine.FramesToVerify=engine.TrimAt=178;
    var stage=Path.Combine(dir,"重新校验.mp4");
    var direct=processor.Process(scanned.Result.Files.Single(),new Recipe(),"test",stage,new Progress<Reading>(),default);
    Until(()=>direct.IsCompleted);
    direct.GetAwaiter().GetResult();
    Check(File.Exists(stage),"H.264 直读的两帧差额与解码重排延迟一致，校验后封装");
    engine.TrimAt=null;
    engine.FramesToVerify=null;
    var devices=EngineHost.ParseDevices("0. Intel\n Type: Integrated GPU\n3. NVIDIA RTX\n Type: Discrete GPU\n Device ID: 0x1234");
    var discrete=new Engine("","",devices).Pick(new Recipe());
    Check(discrete.Id==3 && discrete.Identity.Contains("0x1234"),"优先选择独显，保留真实设备号和身份");
    Check(EngineHost.Encoder(discrete,new Recipe(Hardware:true))=="h264_nvenc" &&
        EngineHost.Encoder(devices[0],new Recipe(Hevc:true,Hardware:true))=="hevc_qsv" &&
        EngineHost.Encoder(new Adapter(7,"AMD Radeon",true,""),new Recipe(Hardware:true))=="h264_amf","按厂商选择硬件编码器");
    foreach(var adapter in new[]{devices[0],discrete,new Adapter(7,"AMD Radeon",true,"")})
    foreach(var hevc in new[]{false,true})
    {
        var recipe=new Recipe(Hevc:hevc,Hardware:true);
        var encoder=EngineHost.Encoder(adapter,recipe);
        var values=EngineHost.Arguments(new(new("","",[adapter]),adapter,encoder,"test"),recipe,"in","out");
        Check(values[values.IndexOf("-d")+1]==adapter.Id.ToString() &&
            values[values.IndexOf("--pix-fmt")+1]=="nv12" && values[values.IndexOf("-c")+1]==encoder &&
            !values.Any(v=>v.StartsWith("crf=")),"硬件命令行设备、像素格式与质量参数 "+encoder);
    }
    var installPath=Path.Combine(dir,"应用","tools","video2x");
    var installer=new EngineHost(local,installPath);
    var invalid=Path.Combine(dir,"错误.zip");
    File.WriteAllBytes(invalid,[0,1,2]);
    async Task<bool> InvalidPackage()
    {
        try { await installer.Import(invalid,default); return false; }
        catch(InvalidDataException ex){ return ex.Message.Contains("校验失败"); }
    }
    var rejected=InvalidPackage();Until(()=>rejected.IsCompleted);
    Check(rejected.Result && !Directory.Exists(installPath) && !installer.Installed,"错误安装包在解压前拒绝");
    using(var damaged=File.OpenWrite(invalid))damaged.SetLength(196989277);
    rejected=InvalidPackage();Until(()=>rejected.IsCompleted);
    Check(rejected.Result && !Directory.Exists(installPath),"同等大小的伪造包无法通过 SHA-256 校验");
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
            var key=host.Prepare(new Recipe(mode,mode==Preset.Camera?4:2),default);
            Until(()=>key.IsCompleted);
            Check(key.GetAwaiter().GetResult().Key.Length>100,"检查工具与模型 "+mode);
        }
    }
    if(Environment.GetEnvironmentVariable("SHILIU_VIDEO2X_ZIP") is {} zip)
    {
        Directory.CreateDirectory(installPath);
        var marker=Path.Combine(installPath,"保留.txt");
        File.WriteAllText(marker,"keep");
        var prior=installer.DirectoryPath;
        var conflict=installer.Import(zip,default);
        Until(()=>conflict.IsCompleted);
        Check(conflict.Exception?.GetBaseException() is IOException && File.ReadAllText(marker)=="keep"
            && installer.DirectoryPath==prior,"默认目录有文件时不覆盖，保留原工具配置");
        File.Delete(marker);
        var import=installer.Import(zip,default);
        Until(()=>import.IsCompleted);
        Check(import.GetAwaiter().GetResult().Directory==installPath && new EngineHost(local,installPath).Installed
            && !File.Exists(local.Location("video2x-directory.txt")) &&
            !Directory.EnumerateDirectories(Path.GetDirectoryName(installPath)!,"*.install-*").Any(),
            "真实 ZIP 校验、解压、设备检查和重启识别，默认目录随应用移动");
        var wrongFolder=installer.Select(dir,default);
        Until(()=>wrongFolder.IsCompleted);
        Check(wrongFolder.Exception?.GetBaseException() is EnvironmentFailure && installer.DirectoryPath==installPath,
            "选错工具目录保留原安装");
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
    public string DefaultDirectory=>directory;
    public bool Installed {get;set;}=true;
    public int Inspections;
    public Task<Engine> Inspect(string? path,CancellationToken ct)
    {
        Inspections++;
        if(!Installed) throw new EnvironmentFailure("未安装测试组件");
        return Task.FromResult(new Engine(directory,"test",[new Adapter(0,"测试设备",false,"test")]));
    }
    public Task<Engine> Select(string path,CancellationToken ct)=>Inspect(path,ct);
    public Task<Engine> Import(string path,CancellationToken ct)=>throw new NotSupportedException();
    public string Key="test";
    public int Runs;
    public async Task<Binding> Prepare(Recipe r,CancellationToken ct)
    {
        var e=await Inspect(null,ct);
        return new(e,e.Pick(r),"libx264",Key);
    }
    public void Run(string[] args)
    {
        var info=new ProcessStartInfo(Path.Combine(directory,"ffmpeg.exe")){UseShellExecute=false,CreateNoWindow=true};
        foreach(var arg in new[]{"-nostdin","-v","error"}.Concat(args))info.ArgumentList.Add(arg);
        using var p=Process.Start(info)!;
        p.WaitForExit();
        if(p.ExitCode!=0)throw new IOException("测试 FFmpeg 失败");
    }
    public long? FramesToVerify;
    public int? TrimAt;
    public async Task<EncodeResult> Encode(Binding e,Recipe recipe,string input,string output,IProgress<Reading> progress,CancellationToken ct)
    {
        Runs++;
        if(Block){ Entered=true;await Task.Delay(Timeout.Infinite,ct); }
        progress.Report(new("优化中",.5,15));
        var filter=TrimAt is int end?$"trim=end_frame={end},scale=640:360":"scale=640:360";
        await Task.Run(()=>Run(["-i",input,"-vf",filter,"-an","-c:v","libx264",output]),ct);
        return new(FramesToVerify);
    }
}
