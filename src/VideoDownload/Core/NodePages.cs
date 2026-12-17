namespace VideoDownload.Core;

// 节点路径用于定位。显式文件另存稳定引用，不持有旧节点、能力或加载器。
internal record FileIntent(string Site, string Key, string Title)
{
    public bool Matches(Node node) => node.File is { } file && file.Site == Site && file.Key == Key;
}

internal record RefreshTarget(string Title, string[] Path, FileIntent? File = null)
{
    public bool Matches(Node node) => node.Id == Path[^1]
        && (File?.Matches(node) ?? (node.File != null || node.HasMore || node.Children.Count > 0));
}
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
    private PageLoader? firstPage;
    private readonly List<Node> fetched = [];

    /// <summary>每次只提交完整的一页。保留失败前的游标，允许原地重试。</summary>
    public Task Expand(CancellationToken token, IEnumerable<RefreshTarget>? targets = null)
    {
        if (pending is { IsCompleted: false })
            return pending.WaitAsync(token);
        pending = ReadPage(refreshPending, token, targets);
        return pending;
    }

    /// <summary>标记旧身份查到的内容。关闭的类型可以等到重新启用后再查询。</summary>
    public void InvalidateFiles()
    {
        if (!owner.RefreshOnIdentityChange)
            return;
        identityVersion++;
        Issue = null;
        if (firstPage != null)
            refreshPending = true;
    }

    // 仅在尚未发布的新页上恢复原路径。找不到中间目录时不遍历无关分支。
    private static async Task RestorePaths(List<Node> roots, Dictionary<string, RefreshTarget> remaining,
        CancellationToken token)
    {
        var nodes = roots.SelectMany(n => n.Walk()).ToDictionary(n => n.Id);
        foreach (var (id, target) in remaining.ToArray())
        {
            if (!nodes.ContainsKey(id))
            {
                for (var i = 0; i + 1 < target.Path.Length; i++)
                {
                    if (!nodes.TryGetValue(target.Path[i], out var parent))
                        continue;
                    var childId = target.Path[i + 1];
                    while (!nodes.ContainsKey(childId) && !nodes.ContainsKey(id) && parent.HasMore)
                    {
                        var start = parent.Children.Count;
                        await parent.Expand(token);
                        foreach (var child in parent.Children.Skip(start).SelectMany(n => n.Walk()))
                            nodes.Add(child.Id, child);
                    }
                }
            }
            if (nodes.TryGetValue(id, out var found) && target.Matches(found))
                remaining.Remove(id);
        }
    }

    private async Task ReadPage(bool refresh, CancellationToken token, IEnumerable<RefreshTarget>? targets)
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
            var retained = previous == null ? owner.Children : owner.Children.Where(n => !previous.Contains(n));
            var ids = retained.Select(n => n.Id).ToHashSet();
            var remaining = targets?.ToDictionary(t => t.Path[^1]);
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
                if (page.Items.Any(n => !ids.Add(n.Id)))
                    throw new InvalidDataException("目录中存在重复节点，请重新解析。");
                if (remaining is { Count: > 0 })
                {
                    await RestorePaths(page.Items, remaining, token);
                    token.ThrowIfCancellationRequested();
                    if (version != identityVersion)
                        return;
                }
                incoming.AddRange(page.Items);
                next = page.Next;
                count++;
            } while (refresh && next != null && (count < pages || remaining?.Count > 0));
            if (previous != null)
            {
                owner.Children.RemoveAll(previous.Contains);
                fetched.Clear();
                pages = 0;
            }
            if (owner.RefreshOnIdentityChange)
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
            var site = e.Site ?? owner.LoaderSite ?? owner.File?.Site;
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
