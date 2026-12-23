namespace VideoDownload.Core;

// 返回是否还需继续读取下一页。调用方决定哪些路径需要恢复。
internal delegate Task<bool> RestorePage(List<Node> items, CancellationToken token);
internal record LoadIssue(string Message, bool RequiresLogin = false, string? Site = null);

/// <summary>一次目录加载的游标、请求和身份刷新状态。只替换本加载器产生的子树。</summary>
internal sealed class NodePages(Node owner)
{
    public PageLoader? Next { get; set; }
    public bool RefreshPending => refreshPending;
    public IEnumerable<Node> LoadedRoots => fetched;
    public bool HasMore => refreshPending || Next != null;
    public LoadIssue? Issue { get; private set; }
    public LoadState State => loading ? LoadState.Loading : Issue != null ? LoadState.Failed
        : !HasMore ? LoadState.Complete : pages > 0 ? LoadState.Partial : LoadState.Unloaded;
    private bool loading, refreshPending;
    private Task? pending;
    private int pages, identityVersion;
    public int Count => pages;
    // 站点在创建 Catalog 前也可以预加载，此时尚无入口上下文，空目标待匹配时按入口处理。
    private readonly HashSet<string?> identities = [];
    public bool Requires(string site, string entrySite) =>
        identities.Contains(site) || (site == entrySite && identities.Contains(null));
    private PageLoader? firstPage;
    private readonly List<Node> fetched = [];

    /// <summary>每次只提交完整的一页。保留失败前的游标，允许原地重试。</summary>
    public Task Expand(CancellationToken token, string? entrySite = null, RestorePage? restore = null)
    {
        if (pending is { IsCompleted: false })
            return pending.WaitAsync(token);
        pending = ReadPage(refreshPending, token, entrySite, restore);
        return pending;
    }

    /// <summary>标记旧身份查到的内容。关闭的类型可以等到重新启用后再查询。</summary>
    public void InvalidateFiles()
    {
        identityVersion++;
        Issue = null;
        if (firstPage != null && !refreshPending)
        {
            owner.TreeIds?.Detach(fetched);
            refreshPending = true;
        }
    }

    private async Task ReadPage(bool refresh, CancellationToken token, string? entrySite, RestorePage? restore)
    {
        var loader = refresh ? firstPage : Next;
        if (loading || loader == null)
            return;
        var version = identityVersion;
        loading = true;
        try
        {
            // 换号可能改变分页边界。至少恢复原页数，再查到所有指定节点或末页。
            // 先在本地收齐，任意一页失败都不替换已展示的文件。
            var previous = refresh ? fetched.ToHashSet() : null;
            // 重放多页时先拒绝重复页，避免尚未找齐目标时反复追同一游标。
            HashSet<string>? replayed = refresh ? [] : null;
            var moreTargets = false;
            var incoming = new List<Node>();
            var count = 0;
            var next = loader;
            do
            {
                token.ThrowIfCancellationRequested();
                var page = await next(token);
                token.ThrowIfCancellationRequested();
                // 换号之前发出的请求即使正常完成，也不能发布旧目录或覆盖新游标。
                if (version != identityVersion)
                    return;
                if (replayed != null && page.Items.Any(n => !replayed.Add(n.Id)))
                    throw NodeIds.Duplicate();
                if (restore != null)
                {
                    moreTargets = await restore(page.Items, token);
                    token.ThrowIfCancellationRequested();
                    if (version != identityVersion)
                        return;
                }
                incoming.AddRange(page.Items);
                next = page.Next;
                count++;
            } while (refresh && next != null && (count < pages || moreTargets));
            // 站点预加载首页时可能还没有 Catalog，挂入外层目录后会重新绑定。
            (owner.TreeIds ?? NodeIds.Bind(owner)).Add(incoming);
            if (previous != null)
            {
                owner.Children.RemoveAll(previous.Contains);
                fetched.Clear();
                pages = 0;
            }
            // 可能要到后续页才发现该目录需要另一个身份。
            firstPage ??= loader;
            fetched.AddRange(incoming);
            owner.Children.AddRange(incoming);
            pages += count;
            Next = next;
            refreshPending = false;
            Issue = null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) when (version != identityVersion) { }
        catch (LoginRequired e)
        {
            // 选择会话在最内层就补齐入口回退，外层重建只记录并转交该授权目标。
            var site = e.Site ?? owner.LoaderIdentity(entrySite);
            identities.Add(site);
            Issue = new(e.Message, true, site);
            if (site == e.Site)
                throw;
            throw new LoginRequired(e.Message, site);
        }
        catch (Exception e)
        {
            Issue = new(LocalData.Reason(e));
            throw;
        }
        finally { loading = false; }
    }
}
