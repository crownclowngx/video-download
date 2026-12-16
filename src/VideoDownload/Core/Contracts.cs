namespace VideoDownload.Core;

/// <summary>
/// 一份可独立交付的文件。Site 用于查找处理方，Key 只交给该处理方解释。
/// Key 要能跨进程重新定位资源，不能放临时签名地址或登录凭据。
/// 同一个内容的正文、字幕和附件使用相同 CountId，底栏按 Site 和 CountId 去重。
/// Default 表示该文件类型的初始开关，用户手工修改后以本次选择为准。
/// </summary>
public record Resource(
    string Site,
    string Key,
    string Type,
    string Extension,
    string CountId,
    string Unit,
    bool Media = false,
    bool Default = true
);

/// <summary>
/// 快捷范围是目标子树的并集。Label 只用于显示，Targets 可跨越多个层级。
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
);

/// <summary>
/// 资源树中的一次出现。Id 在当前树内唯一，不能用标题、可见行号或磁盘路径代替。
/// 自身文件与子节点可同时存在。Load 非空表示还有待解析内容，不能只看 Children.Count。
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
    public Func<CancellationToken, Task<List<Node>>>? Load { get; set; }
    public string? OptionalType { get; init; }
    private Func<CancellationToken, Task<List<Node>>>? reload;
    private List<Node> fetched = [];

    public IEnumerable<Node> Walk() => Children.SelectMany(n => n.Walk()).Prepend(this);

    /// <summary>
    /// 先在局部变量中完成查询，再将整批结果挂到树上。请求取消或失败时保留 Load，允许重试。
    /// 两次展开重叠时，后完成的旧回调不得再追加同一批子节点。
    /// </summary>
    public async Task Expand(CancellationToken token)
    {
        if (Load is not { } load)
            return;
        var children = await load(token);
        token.ThrowIfCancellationRequested();
        if (Load != load)
            return;
        Children.AddRange(children);
        fetched = children;
        reload = load;
        Load = null;
    }

    /// <summary>
    /// 切换身份后重新发现可选附件。只替换上次由加载器产生的节点，保留原有正文和目录。
    /// </summary>
    public async Task RefreshFiles(CancellationToken token)
    {
        if (OptionalType == null || reload == null)
            return;
        var updated = await reload(token);
        token.ThrowIfCancellationRequested();
        Children.RemoveAll(fetched.Contains);
        Children.AddRange(updated);
        fetched = updated;
    }
}

public enum MediaMode
{
    VideoAndAudio,
    Video,
    Audio,
}

/// <summary>
/// 提交时冻结的输出意图。MaxHeight 为零表示最佳可用，非零是上限。
/// 编码、音频和动态范围的空值表示自动匹配，具体可用组合由处理方复查。
/// </summary>
public record Options(
    MediaMode Mode = MediaMode.VideoAndAudio,
    int MaxHeight = 0,
    string Codec = "",
    string Container = "MP4",
    string Audio = "",
    string Range = ""
);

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
/// 当前资源的可选规格和预估字节数。Bytes 可能未知，仅用于预检，不用于断点校验。
/// </summary>
public record Availability(
    Access Access = Access.Allowed,
    string Message = "",
    long? Bytes = null,
    int[]? Heights = null,
    string[]? Codecs = null,
    string[]? Audio = null,
    string[]? Ranges = null
);

public record Output(Resource File, string Path, Options Options);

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
);

public class LoginRequired(string reason) : Exception(reason);

public class RestartRequired(string reason) : Exception(reason);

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
    Task<Catalog> Resolve(string input, CancellationToken token);
    Task<Availability> Inspect(Resource file, Options options, CancellationToken token);
    Task Download(
        Output output,
        string work,
        bool allowRestart,
        IProgress<Transfer> progress,
        CancellationToken token
    );
}

public record LoginStep(string Message, byte[]? Qr = null);

/// <summary>
/// 可选的认证能力。策略负责与平台交互，并在验证身份成功后才完成 Login。
/// 界面只接收临时展示数据。取消令牌用于结束等待和废弃旧会话。
/// </summary>
public interface IAuthProvider
{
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
public sealed class Sites(IEnumerable<ISite> sites, IEnumerable<IAuthProvider> accounts)
{
    public readonly Dictionary<string, ISite> All = sites.ToDictionary(s => s.Id);
    public readonly Dictionary<string, IAuthProvider> Accounts = accounts.ToDictionary(a => a.Site);

    public ISite Match(string input) =>
        All.Values.FirstOrDefault(s => s.Matches(input))
        ?? throw new InvalidOperationException("暂不支持该地址，请检查链接或资源编号。");
}
