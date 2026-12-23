namespace VideoDownload.Manifests;

public sealed class Subscription(Recommendations catalog)
{
    public Recommendations Catalog { get; } = catalog;
    public Recommendation? Latest => Catalog.Index?.Items.SingleOrDefault();
    public bool Changed => Latest != null && Catalog.Changed(Latest);
    public bool Checking { get; internal set; }
    public string? Error { get; internal set; }
    public bool NeedsFullCheck { get; internal set; }
}

/// <summary>按规范化后的发布地址隔离订阅。同一清单的工作文件、个人编辑和历史仍归原资源库条目所有。</summary>
public sealed class Subscriptions(ISubscriptionResolver resolver, IPublicationStore store,
    ManifestLibrary library, IRecommendationDirectory? directory = null)
{
    private readonly Dictionary<string, Subscription> sources = new(StringComparer.Ordinal);

    public Recommendations Open(string address, string? digest = null)
    {
        var source = resolver.Open(address, digest);
        return new Recommendations(source, store, library);
    }

    internal Recommendations OpenRecommended(string address) =>
        new((directory ?? throw new InvalidDataException("推荐来源不可用。")).Open(address), store, library, recommended: true);

    public ShelfEntry? Find(string address) => library.Entries.FirstOrDefault(e => e.Installed?.Source == address);
    public bool HasUpdates => sources.Values.Any(s => s.Changed && s.Error == null && !s.NeedsFullCheck);
    public IEnumerable<ShelfEntry> Entries => library.Entries.Where(IsSubscribed);
    public static bool IsSubscribed(ShelfEntry entry) => entry.Installed is { } saved &&
        Uri.TryCreate(saved.Source, UriKind.Absolute, out var u) && u.Scheme == "https";

    public Subscription For(ShelfEntry entry)
    {
        var installed = entry.Installed ?? throw new InvalidOperationException();
        if (sources.TryGetValue(installed.Source, out var state)) return state;
        var catalog = installed.Recommended ? OpenRecommended(installed.Source) : Open(installed.Source, installed.Options.Digest);
        try { catalog.Load(); }
        catch (Exception e) when (ManifestLibrary.FileProblem(e)) { /* 可从已安装版本重新检查。 */ }
        catalog.Seed(installed);
        return sources[installed.Source] = new Subscription(catalog);
    }

    public ShelfEntry Subscribe(Recommendations catalog, InstalledEdition preview, SubscriptionOptions options,
        ShelfEntry? replace = null, Manifest? merged = null)
    {
        if (catalog.Address != preview.Source) throw new InvalidDataException("预览地址已改变。");
        if (Find(catalog.Address) is { } duplicate && duplicate != replace) return duplicate;
        if (replace != null && (replace.Document.Id != preview.Original.Id || replace.Working != null ||
            replace.Pending != null || replace.IsDraft || replace.Error != null))
            throw new InvalidDataException("更换地址需保持清单编号一致，并先完成本地编辑。");
        var target = preview with { Options = options };
        catalog.Remember(target);
        ShelfEntry saved;
        if (replace == null) saved = catalog.Install(target, null, target.Original);
        else if (!IsSubscribed(replace))
        {
            library.Associate(replace, target);
            saved = replace;
        }
        else
        {
            var old = replace.Installed!.Source;
            library.Replace(replace, merged ?? target.Original, target, replace.LastHash!);
            sources.Remove(old);
            saved = replace;
        }
        sources[catalog.Address] = new(catalog);
        return saved;
    }

    public void Configure(ShelfEntry entry, SubscriptionOptions? options)
    {
        var installed = entry.Installed ?? throw new InvalidOperationException();
        if (entry.Pending != null) throw new IOException("请先完成未结束的保存。");
        var next = options == null ? null : installed with { Options = options };
        library.Save(entry with { Installed = next });
        entry.Installed = next;
        if (next == null)
        {
            entry.Modified = false;
            sources.Remove(installed.Source);
        }
    }

    // 在窗口上下文依次提交，网络等待期间用户可以编辑、取消订阅或更换地址。
    public async Task Check(ShelfEntry entry, bool full, bool startup, Func<bool> canWrite, CancellationToken ct)
    {
        var saved = entry.Installed;
        if (saved == null || startup && !saved.Options.Startup) return;
        var state = For(entry);
        if (state.Checking) return;
        bool Current() => !ct.IsCancellationRequested && ReferenceEquals(entry.Installed, saved) &&
            ReferenceEquals(Find(saved.Source), entry);
        state.Checking = true;
        state.Error = null;
        state.NeedsFullCheck = false;
        try
        {
            var catalog = state.Catalog;
            InstalledEdition? body = null;
            if (!full)
            {
                try { await catalog.Check(ct); }
                catch (FullCheckRequired) when (saved.Options.FullCheck) { full = true; }
            }
            if (!Current()) return;
            if (full)
            {
                body = await catalog.Preview(ct);
                if (!Current()) return;
                if (body.Original.Id != entry.Document.Id) throw new InvalidDataException("订阅的清单编号已改变。");
                catalog.Remember(body);
            }
            if (state.Latest is not { } latest || latest.Id != saved.Original.Id)
                throw new InvalidDataException("清单编号已改变。");
            if (!startup || !saved.Options.Automatic || !state.Changed || !canWrite() ||
                !catalog.CanAutoUpdate(entry) || !await catalog.Forward(entry, latest, ct)) return;
            if (!Current() || !canWrite()) return;
            body ??= await catalog.Fetch(latest, latest.Version, ct);
            if (!Current() || !canWrite()) return;
            library.Refresh(entry);
            if (!catalog.CanAutoUpdate(entry)) return;
            catalog.Install(body, entry, body.Original);
        }
        catch (FullCheckRequired) { state.NeedsFullCheck = true; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            state.Error = ex switch
            {
                InvalidDataException => "来源或清单校验失败",
                HttpRequestException { StatusCode: { } code } => $"请求失败（{(int)code}）",
                HttpRequestException or OperationCanceledException => "网络不可用或请求超时",
                _ => "检查未完成，请重试"
            };
        }
        finally { state.Checking = false; }
    }
}
