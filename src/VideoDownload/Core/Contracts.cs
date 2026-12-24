using System.Text.Json.Serialization;

namespace VideoDownload.Core;

/// <summary>
/// 一份可独立交付的文件。Site 用于查找处理方，Key 只交给该处理方解释。
/// Key 要能跨进程重新定位资源，不能放临时签名地址或登录凭据。
/// 同一个内容的正文、字幕和附件使用相同 CountId，默认按站点隔离，跨站目录可声明共享范围。
/// Default 表示该文件类型的初始开关，用户手工修改后以本次选择为准。
/// </summary>
public record Resource(
    string Site,
    string Key,
    string Type,
    string Extension,
    string CountId,
    string Unit,
    [property: JsonRequired] string TypeId,
    bool Default = true,
    string? TypeScope = null,
    string? CountScope = null
)
{
    [JsonIgnore] public ResourceRef Reference => new(Site, Key);
    [JsonIgnore] public TypeKey Kind => new(TypeScope ?? Site, TypeId);
    [JsonIgnore] public (string Scope, string Id) CountKey => (CountScope ?? Site, CountId);
    [JsonIgnore] public OutputProfile? Profile { get; init; }
    [JsonIgnore] public bool Media => Profile?.Media != null;
    [JsonIgnore] public bool DeferSample { get; init; }
    // 成品后缀已确定，执行时由处理方在写入前核对权限、实际规格和空间。
    [JsonIgnore] public bool InspectOnDownload { get; init; }
    [JsonIgnore] public bool Previewable { get; init; }
}

public readonly record struct TypeKey(string Scope, string Id);
public record TypeHint(TypeKey Key, string Label, bool Enabled = true);

public enum LoadState { Unloaded, Loading, Partial, Complete, Failed }
public delegate Task<ChildPage> PageLoader(CancellationToken token);
public record ChildPage(List<Node> Items, PageLoader? Next = null);

/// <summary>
/// 快捷范围是目标子树的并集。Targets 应已定位，后代可延迟加载。Label 只用于显示。
/// </summary>
public record Scope(string Label, params string[] Targets);

/// <summary>
/// 目录开关由来源声明。只有 Folder 与 Id 匹配的节点才参与这条规则。
/// </summary>
public record FolderRule(string Id, string Label, bool Enabled = true);

/// <summary>
/// 一次解析的结果。Source 用于再次下载，Focus 标记入口位置，Initial 决定默认勾选。
/// 三者各自独立，用户取消勾选后仍可看到入口位置。
/// </summary>
public record Catalog(
    string Site,
    string Title,
    string Source,
    string? Cover,
    Node Root,
    string? Focus,
    string[] Initial,
    Scope[] Scopes,
    FolderRule[] Folders
)
{
    public CatalogKey Key => new(Site, Source);

    internal Node[] InvalidateIdentity(string site)
    {
        var affected = Root.Walk().Where(n => n.DependsOn(site, Site)).ToArray();
        foreach (var node in affected)
            node.InvalidateFiles();
        return affected;
    }
}

public readonly record struct CatalogKey(string Site, string Source);

/// <summary>
/// 资源树中的一次出现。Id 在当前树内唯一，不能用标题、可见行号或磁盘路径代替。
/// 自身文件与子节点可同时存在。HasMore 表示还有待解析内容，不能只看 Children.Count。
/// </summary>
public sealed class Node(string id, string title)
{
    public string Id { get; } = id;
    public string Title { get; } = title;
    public string? Folder { get; init; }
    public string? Number { get; init; }
    public string? Label { get; init; }
    // 唯一的中间分组可与父行合并显示。原节点仍负责加载附件、继承勾选和生成路径。
    public bool InlineWithParent { get; init; }
    public string? Note { get; set; }
    public Resource? File { get; init; }
    public List<Node> Children { get; } = [];
    public PageLoader? LoadPage
    {
        get => pages?.Next;
        set => (pages ??= new NodePages(this)).Next = value;
    }
    /// <summary>仅手动展开或直接选中时加载，例如分支的下一步选项。</summary>
    public bool LoadOnlyOnDemand { get; init; }
    /// <summary>
    /// 加载器可能产生的可选文件类型。关闭全部声明的类型时可以跳过该加载器。
    /// 空列表表示普通目录，即使当下没有已知文件，选中后也须核对其余目录。
    /// </summary>
    public TypeHint[] OptionalTypes { get; init; } = [];
    /// <summary>目录的默认授权来源。省略时跟随入口，与自身文件的处理方无关。</summary>
    public string? LoaderSite { get; init; }
    internal string? LoaderIdentity(string? entrySite) => LoaderSite ?? entrySite;
    /// <summary>身份变化后重新发现该加载器已返回的内容，与文件类型和分页方式无关。</summary>
    public bool RefreshOnIdentityChange { get; init; }
    /// <summary>额外依赖的授权方。登录挑战中发现的身份也会在本次目录会话内保留。</summary>
    public string[] IdentitySites { get; init; } = [];
    internal bool DependsOn(string site, string entrySite) =>
        (RefreshOnIdentityChange && LoaderIdentity(entrySite) == site)
        || IdentitySites.Contains(site) || pages?.Requires(site, entrySite) == true;
    private NodePages? pages;
    internal NodeIds? TreeIds { get; set; }
    internal int LoadedPages => pages?.Count ?? 0;
    public bool HasMore => pages?.HasMore == true;
    public LoadState State => pages?.State ?? LoadState.Complete;
    internal LoadIssue? Issue => pages?.Issue;
    internal bool RefreshPending => pages?.RefreshPending == true;
    internal IEnumerable<Node> LoadedRoots => pages?.LoadedRoots ?? [];
    internal IEnumerable<Node> LoadedNodes => LoadedRoots.SelectMany(child => child.Walk());
    // 旧树仅用于恢复选择，不能展示、检查规格或加入任务。静态子节点仍有效。
    internal IEnumerable<Node> CurrentChildren => RefreshPending ? Children.Except(LoadedRoots) : Children;
    internal IEnumerable<Node> CurrentTree() => CurrentChildren.SelectMany(n => n.CurrentTree()).Prepend(this);
    public IEnumerable<Node> Walk() => Children.SelectMany(n => n.Walk()).Prepend(this);

    public Task Expand(CancellationToken token) => pages?.Expand(token) ?? Task.CompletedTask;
    internal Task Expand(CancellationToken token, string entrySite, RestorePage? restore = null) =>
        pages?.Expand(token, entrySite, restore) ?? Task.CompletedTask;
    public void InvalidateFiles() => pages?.InvalidateFiles();
}

/// <summary>只持久化影响成品的选项。固定文件不携带媒体配置。</summary>
public record Options(string Format = "", MediaOptions? Media = null)
{
    internal bool RequiresGroup => Format != "" || Media?.RequiresGroup == true;
    internal Options WithoutGroup() => new(Media: Media?.WithoutGroup());
    internal Options ForBatch() => Media == null ? this : this with { Media = Media.ForBatch() };
}

/// <summary>
/// 描述一次操作的可用性，和账号是否已登录分别判断。Suggested 可直接提交，Required 才阻塞。
/// </summary>
public enum Access
{
    Allowed,
    Suggested,
    Required,
    Denied,
    Unknown,
}

/// <summary>
/// 当前资源的可选规格和预估字节数。Bytes 是成品估算，TemporaryBytes 是同时存在的额外暂存开销。
/// </summary>
public record Availability(
    Access Access = Access.Allowed,
    string Message = "",
    long? Bytes = null,
    string? Extension = null,
    bool Estimated = false,
    string? LoginSite = null,
    long TemporaryBytes = 0,
    MediaAvailability? Media = null
);

/// <summary>用于选择页预览的内存内容。适配器按文件返回文字或图片字节。</summary>
public record FilePreview(string? Text = null, byte[]? Image = null);

/// <summary>跨进程定位同一份资源。任务不携带目录展示、选项候选或类型开关。</summary>
public readonly record struct ResourceRef([property: JsonRequired] string Site, [property: JsonRequired] string Key);

public record Output(ResourceRef File, string Path, Options Options)
{
    // 仅组内有意义的选项需要携带作用域。其余任务不依赖配置组名称。
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OptionScope { get; init; }
}

/// <summary>
/// 当前步骤可用的恢复方式。Bytes 允许按字节继续，Segment 仅保证已完成段，
/// Step 表示可复用上一步的输入，Restart 则必须明确告知用户重下范围。
/// </summary>
public enum Recovery
{
    Checking,
    Restart,
    Bytes,
    Segment,
    Step,
}

public record Transfer(
    string Stage,
    long Received = 0,
    long? Total = null,
    Recovery Recovery = Recovery.Checking,
    double Speed = 0
)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Processing { get; init; }
}

public enum TransferPhase { Downloading, WaitingForConnection, Processing, Preparing }

/// <summary>按文件执行轮次观察传输。并行分块共享同一个会话，重试时重新创建。</summary>
public interface ITransferMonitor
{
    ITransferSession Begin();
}

public interface ITransferSession : IDisposable
{
    TransferPhase Phase { get; }
}

public class LoginRequired(string reason, string? site = null) : Exception(reason)
{
    public string? Site { get; } = site;
}

public class RestartRequired(string reason) : Exception(reason);

/// <summary>处理方暂时不接受新任务。暂停同一处理方的待执行文件，等待用户手动继续。</summary>
public sealed class SitePauseRequired(string reason, bool requiresConfirmation = false) : Exception(reason)
{
    public bool RequiresConfirmation { get; } = requiresConfirmation;
}

/// <summary>
/// 公共流程只依赖识别、目录、预检和执行四个操作。站点内部可以自行组合解析器与下载策略。
/// Inspect 不创建输出文件。Download 接收的 Output.Path 是暂存路径，返回时应已完成成品校验。
/// 队列拥有最终发布权。只有用户明确确认重下，allowRestart 才能为真。
/// </summary>
public interface ISite
{
    string Id { get; }
    string Name { get; }
    bool Matches(string input);
    /// <summary>从一条分享文案提取本站支持的地址。直接命中的输入无需再次提取。</summary>
    IEnumerable<string> ExtractInputs(string text) => [];
    Task<Catalog> Resolve(string input, CancellationToken token);
    /// <summary>同一处理方的相邻文件是否允许限量并行核对。默认顺序执行。</summary>
    bool SupportsParallelInspection => false;
    /// <summary>同一任务中的独立文件是否可以同时传输。</summary>
    bool SupportsParallelDownloads => false;
    /// <summary>声明跨任务的文件并发上限默认值，未声明时只受任务设置限制。</summary>
    int? DefaultDownloadLimit => null;
    /// <summary>同一资源、规格和后缀的成品是否可跨路径判重。</summary>
    bool StableOutputs => false;
    Task<Availability> Inspect(Resource file, Options options, CancellationToken token);
    /// <summary>按当前输出选项准备预览。站点在资源上声明 Previewable 时选择页才调用。</summary>
    Task<FilePreview?> Preview(Resource file, Options options, CancellationToken token) =>
        Task.FromResult<FilePreview?>(null);
    Task Download(
        Output output,
        string work,
        bool allowRestart,
        IProgress<Transfer> progress,
        CancellationToken token
    );
}

/// <summary>当前步骤完整的展示内容。图片仅在本步骤生效，站点自行生成和解释。</summary>
public record LoginStep(string Message, byte[]? Image = null, WebLoginPage? Web = null);

/// <summary>
/// 可选的认证能力。策略负责与平台交互，并在验证身份成功后才完成 Login。
/// 界面只接收临时展示数据。取消令牌用于结束等待和废弃旧会话。
/// </summary>
public interface IAuthProvider
{
    string Name { get; }
    string Site { get; }
    string? Account { get; }
    string Method { get; }
    Task Login(IProgress<LoginStep> steps, CancellationToken token);
    Task<bool> Validate(CancellationToken token);
    void Logout();
}

/// <summary>
/// 把依赖注入提供的实现按稳定站点标识索引。注册重复标识会在启动时暴露配置错误。
/// </summary>
public sealed class Sites
{
    public readonly Dictionary<string, ISite> All;
    public readonly Dictionary<string, IAuthProvider> Accounts;
    internal readonly InputRoutes Routes;

    public Sites(IEnumerable<ISite> sites, IEnumerable<IAuthProvider> accounts, InputRouting? routing = null)
    {
        All = sites.ToDictionary(s => s.Id);
        Accounts = accounts.ToDictionary(a => a.Site);
        Routes = new InputRoutes(All, routing);
    }

    internal ISite Require(string id) => All.TryGetValue(id, out var site) ? site
        : throw new InvalidOperationException("原处理方不可用，请恢复对应组件或使用原地址新建任务。");

    /// <summary>样本、逐项核对和预检共用同一身份来源和失败分类。</summary>
    public async Task<Availability> Inspect(Resource file, Options options, CancellationToken token)
    {
        Availability info;
        try
        {
            info = await All[file.Site].Inspect(file, options, token);
        }
        catch (LoginRequired e)
        {
            info = new(Access.Required, e.Message, LoginSite: e.Site);
        }
        catch (SitePauseRequired) when (file.InspectOnDownload)
        {
            // 用户主动逐项检查时停止整轮请求，避免把站点限制当作单项失败继续扫描。
            throw;
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            info = new(Access.Unknown, LocalData.Reason(e));
        }
        token.ThrowIfCancellationRequested();
        return info.Access is Access.Required or Access.Suggested
            ? info with { LoginSite = info.LoginSite ?? file.Site }
            : info;
    }

    public ISite Match(string input) => Routes.Unique(input) is { } id ? Require(id)
        : throw new InvalidOperationException("无法唯一识别该地址，请检查链接或分行输入。");
}
