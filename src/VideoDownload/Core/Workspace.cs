namespace VideoDownload.Core;

public interface IWorkspaceStore
{
    Settings Load();
    void Save(Settings snapshot);
}

public sealed class Workspace : IUserWorkspace
{
    private readonly IWorkspaceStore store;
    public IOutputStorage Storage { get; }
    public AppPreferences Preferences => Data;
    public IOutputPreferences OutputPreferences => Data;
    public IReadOnlyList<Job> Jobs { get; }
    public bool SkipDownloaded => Data.SkipDownloaded;
    public int InspectionParallel => Data.InspectionParallel;
    public Settings Data { get; }
    public BookmarkLibrary Library { get; }
    public event Action? StorageChanged;

    // 设置与收藏不会改变调度状态。仅存储进入故障或恢复时通知窗口。
    public bool SavePreferences() => SaveAndNotify();

    internal bool SaveAndNotify()
    {
        var previous = StorageError;
        var saved = TrySave();
        if (previous != StorageError) StorageChanged?.Invoke();
        return saved;
    }

    public Workspace(IWorkspaceStore store, IOutputStorage storage)
    {
        this.store = store;
        Storage = storage;
        Data = store.Load();
        Jobs = Data.Jobs.AsReadOnly();
        Library = new BookmarkLibrary(Data.Library, SaveAndNotify);
        // 进程退出后原运行实例已经消失。等待用户继续，恢复时由站点重新核对断点。
        foreach (var f in Data.Jobs.SelectMany(j => j.Files).Where(e => e.State == Status.Running))
            f.State = Status.Paused;
    }

    public string? StorageError { get; private set; }

    // 任务和清理共享快照。保存失败期间暂停调度和删除，直到最新状态成功落盘。
    internal bool TrySave()
    {
        try
        {
            Save();
            StorageError = null;
            return true;
        }
        catch (Exception e)
        {
            StorageError = "任务保存失败 · " + LocalData.Reason(e);
            return false;
        }
    }

    public void Save() => store.Save(Data);
}
