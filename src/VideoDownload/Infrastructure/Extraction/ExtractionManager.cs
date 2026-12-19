namespace VideoDownload.Infrastructure.Extraction;

public sealed record ToolUpdate(string Resolver, string Scripts, DateTimeOffset Checked)
{
    public bool NewerThan(ToolVersions current) => NewerThan(current.Resolver, current.Scripts);
    internal bool NewerThan(string resolver, string scripts) =>
        Version.Parse(Resolver) > Version.Parse(resolver)
        || (Resolver == resolver && Version.Parse(Scripts) > Version.Parse(scripts));
}
public sealed record ExtractionStatus(string Directory, bool Custom, ToolVersions Versions, string? Previous,
    int Obsolete, ToolUpdate? Update, string PackageDirectory);

public interface IExtractionManagement
{
    bool HasUpdate { get; }
    Task<ExtractionStatus> Inspect(CancellationToken ct);
    Task Select(string? directory, CancellationToken ct);
    Task<ToolUpdate> Check(bool force, CancellationToken ct);
    Task Install(ToolUpdate expected, CancellationToken ct);
    Task Rollback(CancellationToken ct);
    int Clean();
}

/// <summary>应用内的解析请求与设置共用同一份版本指针。更新从不写入随包或用户选择的目录。</summary>
public sealed class ExtractionManager : IExtractionChannel, IExtractionManagement, IDisposable
{
    private sealed record Installation(Guid Id, WheelSet Packages);
    private sealed record State(string? Custom = null, Installation? Active = null, Installation? Previous = null,
        bool CanRollback = false, Installation[]? Retired = null);

    private readonly LocalData data;
    private readonly string bundled;
    private readonly string root;
    private readonly HttpClient http;
    private readonly ExtractionFeed feed;
    private readonly Func<IMediaExtractor,CancellationToken,Task> smoke;
    private readonly SemaphoreSlim slots = new(6);
    private string Manifest => Path.Combine(root, "manifest.json");
    private string LastCheck => Path.Combine(root, "latest.json");

    public ExtractionManager(LocalData data, Func<IMediaExtractor,CancellationToken,Task> smoke,
        string? bundled = null, HttpMessageHandler? handler = null)
    {
        this.data = data;
        this.smoke = smoke;
        this.bundled = bundled ?? Path.Combine(AppContext.BaseDirectory, "tools", "extraction");
        root = data.Location(Path.Combine("tools", "updates", ExtractionTools.Bundle));
        http = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(45), MaxResponseContentBufferSize = 16 * 1024 * 1024
        };
        feed = new(http);
    }

    private FileStream Lock(string name = "switch")
    {
        Directory.CreateDirectory(root);
        return File.Open(Path.Combine(root, name + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static T? Read<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonSerializer.Deserialize<T>(file) ?? throw new ExtractionException(ExtractionError.Integrity);
    }

    private State Current()
    {
        var state = Read<State>(Manifest) ?? new();
        static bool Invalid(Installation entry) => entry == null || entry.Id == Guid.Empty
            || entry.Packages is not { ResolverHash.Length: 64, ScriptsHash.Length: 64 } p
            || !WheelSet.ValidVersions(p.Resolver, p.Scripts);
        if (state.Custom != null && !Path.IsPathFullyQualified(state.Custom)
            || state.Active != null && Invalid(state.Active)
            || state.Previous != null && Invalid(state.Previous)
            || state.Retired?.Any(Invalid) == true)
            throw new ExtractionException(ExtractionError.Integrity);
        return state;
    }

    private void Save(State state) => LocalData.Atomic(Manifest, JsonSerializer.SerializeToUtf8Bytes(state));
    private ExtractionRuntime Runtime(State state) =>
        new(data, state.Custom ?? (Directory.Exists(bundled) ? bundled : null));
    private string Folder(Installation installation) => Path.Combine(root, installation.Id.ToString("N"));
    private string Home(State state) => state.Active == null ? Runtime(state).Baseline : Folder(state.Active);
    private static WheelSet Packages(Installation? item) => item?.Packages ?? WheelSet.Baseline;
    private static string Label(Installation? item) => $"{Packages(item).Resolver} · EJS {Packages(item).Scripts}";

    // 清理和在途请求互斥。切换只写指针，不等待正在解析的页面。
    private FileStream? Lease(Installation? item) => item == null ? null :
        File.Open(Path.Combine(Folder(item), ".lease"), FileMode.Open, FileAccess.Read, FileShare.Read);

    private Task<ExtractionTools> Resolve(State state, CancellationToken ct)
    {
        var runtime = Runtime(state);
        var folder = state.Active == null ? runtime.Baseline : Folder(state.Active);
        return runtime.Resolve(folder, Packages(state.Active), ct);
    }

    public async Task<byte[]> Exchange(byte[] request, CancellationToken ct)
    {
        await slots.WaitAsync(ct);
        try
        {
            var state = Current();
            using var lease = Lease(state.Active);
            var tools = await Resolve(state, ct);
            using var channel = new ProcessChannel(tools.Prepare, TimeSpan.FromSeconds(60));
            return await channel.Exchange(request, ct);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new ExtractionException(ExtractionError.Integrity);
        }
        finally { slots.Release(); }
    }

    private async Task<ToolVersions> Verify(State state, bool online, CancellationToken ct)
    {
        using var lease = Lease(state.Active);
        var tools = await Resolve(state, ct);
        using var channel = new ProcessChannel(tools.Prepare, TimeSpan.FromSeconds(60));
        var extractor = new MediaExtractor(channel);
        var versions = await extractor.Probe(ct);
        var expected = Packages(state.Active);
        if (versions.Resolver != expected.Resolver || versions.Scripts != expected.Scripts)
            throw new ExtractionException(ExtractionError.Version);
        if (online) await smoke(extractor, ct);
        ct.ThrowIfCancellationRequested();
        return versions;
    }

    public bool HasUpdate
    {
        get
        {
            var active = Packages(Current().Active);
            return Cached()?.NewerThan(active.Resolver, active.Scripts) == true;
        }
    }

    public async Task<ExtractionStatus> Inspect(CancellationToken ct)
    {
        var state = Current();
        var versions = await Verify(state, false, ct);
        return new(Runtime(state).Root, state.Custom != null, versions,
            state.CanRollback ? Label(state.Previous) : null, state.Retired?.Length ?? 0,
            Cached(), Home(state));
    }

    public async Task Select(string? directory, CancellationToken ct)
    {
        using var guard = Lock();
        var state = Current() with { Custom = directory == null ? null : Path.GetFullPath(directory) };
        await Verify(state with { Active = null }, false, ct);
        if (state.Active != null) await Verify(state, false, ct);
        Save(state);
    }

    private ToolUpdate? Cached()
    {
        try
        {
            var cached = Read<ToolUpdate>(LastCheck);
            return cached != null && WheelSet.ValidVersions(cached.Resolver, cached.Scripts) ? cached : null;
        }
        catch (JsonException) { return null; }
    }

    private static ToolUpdate Describe(WheelSet packages) =>
        new(packages.Resolver, packages.Scripts, DateTimeOffset.UtcNow);

    public async Task<ToolUpdate> Check(bool force, CancellationToken ct)
    {
        using var guard = Lock("check");
        if (!force && Cached() is { } cached && cached.Checked > DateTimeOffset.UtcNow.AddDays(-1))
            return cached;
        var update = Describe((await feed.Latest(ct)).Packages);
        LocalData.Atomic(LastCheck, JsonSerializer.SerializeToUtf8Bytes(update));
        return update;
    }

    public async Task Install(ToolUpdate expected, CancellationToken ct)
    {
        using var guard = Lock();
        var state = Current();
        var current = await Verify(state, false, ct);
        // 重新获取官方摘要，禁止从检查缓存或 UI 传入下载地址、摘要及可执行文件。
        var offer = await feed.Latest(ct);
        if (offer.Packages.Resolver != expected.Resolver || offer.Packages.Scripts != expected.Scripts
            || !expected.NewerThan(current))
            throw new InvalidOperationException("可用版本已变化，请重新检查更新。");
        var next = new Installation(Guid.NewGuid(), offer.Packages);
        var folder = Directory.CreateDirectory(Folder(next)).FullName;
        try
        {
            File.Create(Path.Combine(folder, ".lease")).Dispose();
            await feed.Download(offer, folder, ct);
            var retired = state.Retired ?? [];
            if (state.Previous != null) retired = [..retired, state.Previous];
            var candidate = state with { Active = next, Previous = state.Active, CanRollback = true, Retired = retired };
            await Verify(candidate, true, ct);
            Save(candidate);
        }
        catch
        {
            TryRemove(next);
            throw;
        }
    }

    public async Task Rollback(CancellationToken ct)
    {
        using var guard = Lock();
        var state = Current();
        if (!state.CanRollback) throw new InvalidOperationException("暂无可回滚的版本。");
        var target = state with { Active = state.Previous, Previous = state.Active };
        await Verify(target, false, ct);
        Save(target);
    }

    public int Clean()
    {
        using var guard = Lock();
        var state = Current();
        var keep = (state.Retired ?? []).Where(item =>
            item.Id == state.Active?.Id || item.Id == state.Previous?.Id || !TryRemove(item)).ToArray();
        Save(state with { Retired = keep });
        return (state.Retired?.Length ?? 0) - keep.Length;
    }

    private bool TryRemove(Installation item)
    {
        try
        {
            var path = Folder(item);
            if (!Directory.Exists(path)) return true;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            var marker = Path.Combine(path, ".lease");
            using (File.Open(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                foreach (var (name, _) in item.Packages.Files()) File.Delete(Path.Combine(path, name));
            File.Delete(marker);
            Directory.Delete(path, false);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public void Dispose()
    {
        http.Dispose();
        slots.Dispose();
    }
}
