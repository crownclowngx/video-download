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
    bool Media = false,
    bool Default = true,
    string? TypeScope = null,
    string? CountScope = null
)
{
    [JsonIgnore] public TypeKey Kind => new(TypeScope ?? Site, TypeId);
    [JsonIgnore] public (string Scope, string Id) CountKey => (CountScope ?? Site, CountId);
    [JsonIgnore] public OutputProfile? Profile { get; init; }
    [JsonIgnore] public bool Previewable { get; init; }
}

public readonly record struct TypeKey(string Scope, string Id);
public record TypeHint(TypeKey Key, string Label, bool Enabled = true);

public enum LoadState { Unloaded, Loading, Partial, Complete, Failed }
public delegate Task<ChildPage> PageLoader(CancellationToken token);
public record ChildPage(List<Node> Items, PageLoader? Next = null);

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
    public PageLoader? LoadPage { get; set; }
    /// <summary>仅手动展开或直接选中时加载，例如分支的下一步选项。</summary>
    public bool LoadOnlyOnDemand { get; init; }
    /// <summary>
    /// 加载器可能产生的可选文件类型。关闭全部声明的类型时可以跳过该加载器。
    /// 空列表表示普通目录，即使当下没有已知文件，选中后也须核对其余目录。
    /// </summary>
    public TypeHint[] OptionalTypes { get; init; } = [];
    public string? LoaderSite { get; init; }
    // 身份切换后的刷新失败时也保留待核对状态，避免提交旧身份的附件。
    public bool HasMore => refreshPending || LoadPage != null;
    public LoadState State => loading ? LoadState.Loading : failed ? LoadState.Failed
        : !HasMore ? LoadState.Complete : pages > 0 ? LoadState.Partial : LoadState.Unloaded;
    private bool loading, failed, refreshPending;
    private Task? pending;
    private int pages;
    private PageLoader? firstPage;
    private readonly List<Node> fetched = [];

    public IEnumerable<Node> Walk() => Children.SelectMany(n => n.Walk()).Prepend(this);

    /// <summary>每次只提交完整的一页。保留失败前的游标，允许原地重试。</summary>
    public Task Expand(CancellationToken token)
    {
        if (pending is { IsCompleted: false })
            return pending.WaitAsync(token);
        pending = ReadPage(refreshPending, token);
        return pending;
    }

    /// <summary>标记旧身份查到的附件。关闭的类型可以等到重新启用后再查询。</summary>
    public void InvalidateFiles()
    {
        if (firstPage != null)
            refreshPending = true;
    }

    /// <summary>更换身份时原子替换已加载的附件，正文和未加载分支不变。</summary>
    public async Task RefreshFiles(CancellationToken token)
    {
        if (OptionalTypes.Length == 0)
            return;
        if (pending is { IsCompleted: false })
            await pending.WaitAsync(token);
        if (firstPage != null)
        {
            refreshPending = true;
            pending = ReadPage(true, token);
            await pending;
        }
    }

    private async Task ReadPage(bool refresh, CancellationToken token)
    {
        var loader = refresh ? firstPage : LoadPage;
        if (loading || loader == null)
            return;
        loading = true;
        try
        {
            // 刷新到原来的页数。任意一页失败都不替换已展示的文件。
            var incoming = new List<Node>();
            var count = 0;
            var next = loader;
            do
            {
                token.ThrowIfCancellationRequested();
                var page = await next(token);
                token.ThrowIfCancellationRequested();
                incoming.AddRange(page.Items);
                next = page.Next;
                count++;
            } while (refresh && next != null && count < pages);
            var retained = refresh ? Children.Except(fetched) : Children;
            var ids = retained.Select(n => n.Id).ToHashSet();
            if (incoming.Any(n => !ids.Add(n.Id)))
                throw new InvalidDataException("目录中存在重复节点，请重新解析。");
            if (refresh)
            {
                Children.RemoveAll(fetched.Contains);
                fetched.Clear();
                pages = 0;
            }
            if (OptionalTypes.Length > 0)
            {
                firstPage ??= loader;
                fetched.AddRange(incoming);
            }
            Children.AddRange(incoming);
            pages += count;
            LoadPage = next;
            refreshPending = false;
            failed = false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (LoginRequired e) when (e.Site == null)
        {
            failed = true;
            throw new LoginRequired(e.Message, LoaderSite ?? File?.Site);
        }
        catch
        {
            failed = true;
            throw;
        }
        finally { loading = false; }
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
    string Container = "",
    string Audio = "",
    string Range = "",
    string Format = "",
    decimal FrameRate = 0,
    long AudioBitrate = 0,
    string AudioTrack = "",
    bool EmbedChapters = false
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
    string[]? Ranges = null,
    string? Extension = null,
    decimal[]? FrameRates = null,
    long[]? AudioBitrates = null,
    MediaTrackChoice[]? AudioTracks = null,
    bool Estimated = false
);

/// <summary>可显式选择的音轨。Id 用于再次定位，Label 只用于描述语言、编码或码率。</summary>
public record MediaTrackChoice(string Id, string Label);

/// <summary>用于选择页预览的内存内容。适配器按文件返回文字或图片字节。</summary>
public record FilePreview(string? Text = null, byte[]? Image = null);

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

public class LoginRequired(string reason, string? site = null) : Exception(reason)
{
    public string? Site { get; } = site;
}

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
    /// <summary>从一条分享文案提取本站支持的地址。直接命中的输入无需再次提取。</summary>
    IEnumerable<string> ExtractInputs(string text) => [];
    Task<Catalog> Resolve(string input, CancellationToken token);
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
