namespace VideoDownload.Core;

/// <summary>一次目录加载的游标、请求和身份刷新状态。只替换本加载器产生的子树。</summary>
internal sealed class NodePages(Node owner)
{
    public PageLoader? Next { get; set; }
    public bool RefreshPending => refreshPending;
    public IEnumerable<Node> LoadedNodes => fetched.SelectMany(child => child.Walk());
    public bool HasMore => refreshPending || Next != null;
    public LoadState State => loading ? LoadState.Loading : failed ? LoadState.Failed
        : !HasMore ? LoadState.Complete : pages > 0 ? LoadState.Partial : LoadState.Unloaded;
    private bool loading, failed, refreshPending;
    private Task? pending;
    private int pages, identityVersion;
    private PageLoader? firstPage;
    private readonly List<Node> fetched = [];

    /// <summary>每次只提交完整的一页。保留失败前的游标，允许原地重试。</summary>
    public Task Expand(CancellationToken token)
    {
        if (pending is { IsCompleted: false })
            return pending.WaitAsync(token);
        pending = ReadPage(refreshPending, token);
        return pending;
    }

    /// <summary>标记旧身份查到的内容。关闭的类型可以等到重新启用后再查询。</summary>
    public void InvalidateFiles()
    {
        if (!owner.RefreshOnIdentityChange)
            return;
        identityVersion++;
        if (firstPage != null)
            refreshPending = true;
    }

    private async Task ReadPage(bool refresh, CancellationToken token)
    {
        var loader = refresh ? firstPage : Next;
        if (loading || loader == null)
            return;
        var version = identityVersion;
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
                // 换号之前发出的请求即使正常完成，也不能发布旧目录或覆盖新游标。
                if (version != identityVersion)
                    return;
                incoming.AddRange(page.Items);
                next = page.Next;
                count++;
            } while (refresh && next != null && count < pages);
            var previous = refresh ? fetched.ToHashSet() : null;
            var retained = previous == null ? owner.Children : owner.Children.Where(n => !previous.Contains(n));
            var ids = retained.Select(n => n.Id).ToHashSet();
            if (incoming.Any(n => !ids.Add(n.Id)))
                throw new InvalidDataException("目录中存在重复节点，请重新解析。");
            if (previous != null)
            {
                owner.Children.RemoveAll(previous.Contains);
                fetched.Clear();
                pages = 0;
            }
            if (owner.RefreshOnIdentityChange)
            {
                firstPage ??= loader;
                fetched.AddRange(incoming);
            }
            owner.Children.AddRange(incoming);
            pages += count;
            Next = next;
            refreshPending = false;
            failed = false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (LoginRequired e) when (e.Site == null)
        {
            failed = true;
            throw new LoginRequired(e.Message, owner.LoaderSite ?? owner.File?.Site);
        }
        catch
        {
            failed = true;
            throw;
        }
        finally { loading = false; }
    }
}
