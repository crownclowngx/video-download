using System.Security.Cryptography;

namespace VideoDownload.Providers.DingTalk;

// 网站自行管理专用 Edge 环境。业务侧只看该环境的随机标识和复验结论。
public interface IDingBrowser
{
    Task<Guid> Open(DingLink? target, CancellationToken ct);
    Task<bool> Verify(Guid profile, DingLink? target, CancellationToken ct);
    Task<DingPage> Read(Guid profile, DingLink link, CancellationToken ct);
    void Forget(Guid profile);
}

public sealed class DingTalkAccount : IAuthProvider
{
    private readonly IDingBrowser browser;
    private readonly string file;
    private readonly object gate = new();
    private readonly SemaphoreSlim busy = new(1, 1);
    private long epoch;
    private Guid? current;
    private Guid? retired;
    private DingLink? pending;
    private bool verified;
    public DingKind Kind { get; }
    public string Name => Kind switch
    {
        DingKind.Live => "钉钉直播",
        DingKind.Meeting => "钉钉会议",
        DingKind.Drive => "钉盘视频",
        _ => "钉钉闪记"
    };
    public string Site => Authorization(Kind);
    public string Method => "专用浏览器扫码登录";
    public string? Account
    {
        get { lock (gate) return current == null ? null : verified ? "已通过官网复验" : "等待官网复验"; }
    }

    internal static string Authorization(DingKind kind) => kind == DingKind.Live
        ? DingTalkSite.SiteId : "dingtalk-" + kind.ToString().ToLowerInvariant();

    public DingTalkAccount(DingKind kind, LocalData data, IDingBrowser browser)
    {
        Kind = kind;
        this.browser = browser;
        file = data.Location(Site + ".session");
        if (!OperatingSystem.IsWindows() || !File.Exists(file)) return;
        try
        {
            var raw = ProtectedData.Unprotect(File.ReadAllBytes(file), System.Text.Encoding.UTF8.GetBytes(Site),
                DataProtectionScope.CurrentUser);
            try
            {
                if (raw.Length == 16)
                    current = new Guid(raw);
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }
        catch (Exception e) when (e is IOException or CryptographicException or UnauthorizedAccessException) { }
    }

    private LoginRequired Required() => new($"请在官网扫码登录{Name}后再核对视频。", Site);
    internal bool Current(string identity)
    {
        lock (gate) return current != null && identity == current.Value.ToString("N");
    }

    public async Task Login(IProgress<LoginStep> steps, CancellationToken token)
    {
        long version;
        DingLink? target;
        lock (gate) { version = epoch; target = pending; }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(8));
        var ct = limit.Token;
        bool acquired = false;
        Guid? candidate = null;
        try
        {
            await busy.WaitAsync(ct);
            acquired = true;
            lock (gate)
            {
                if (version != epoch)
                {
                    if (current != null && verified) return;
                    throw new InvalidOperationException("本轮钉钉登录已失效。");
                }
            }
            steps.Report(new($"请在专用 Edge 中登录{Name}，用钉钉扫码确认，看到官网内容后关闭此次窗口。请勿开启浏览器同步。"));
            candidate = await browser.Open(target, ct);
            ct.ThrowIfCancellationRequested();
            steps.Report(new("正在复验钉钉身份和访问范围…"));
            if (!await browser.Verify(candidate.Value, target, ct))
                throw new InvalidOperationException("官网未确认当前登录，请在对应视频页面登录后重试。");
            Guid? old;
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                if (epoch != version) throw new InvalidOperationException("本轮钉钉登录已失效。");
                if (OperatingSystem.IsWindows())
                    LocalData.Atomic(file, ProtectedData.Protect(candidate.Value.ToByteArray(),
                        System.Text.Encoding.UTF8.GetBytes(Site), DataProtectionScope.CurrentUser));
                old = current;
                current = candidate;
                epoch++;
                candidate = null;
                verified = true;
                pending = null;
            }
            if (old.HasValue) browser.Forget(old.Value);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("登录钉钉已超时，请重试。");
        }
        finally
        {
            if (acquired) Release();
            if (candidate.HasValue) browser.Forget(candidate.Value);
        }
    }

    public async Task<bool> Validate(CancellationToken token)
    {
        // 仅复验已有绑定，不启动交互登录。超时和网页暂时不可用不删除上次会话。
        await busy.WaitAsync(token);
        try
        {
            Guid profile;
            lock (gate)
            {
                if (!current.HasValue) return false;
                if (verified) return true;
                profile = current.Value;
            }
            var valid = await browser.Verify(profile, null, token);
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (current != profile) return false;
                if (valid) verified = true;
                else Clear();
                return valid;
            }
        }
        finally { Release(); }
    }

    internal async Task<DingPage> Read(DingLink link, CancellationToken token)
    {
        await busy.WaitAsync(token);
        try
        {
            Guid profile;
            lock (gate)
            {
                if (current == null) { pending = link; throw Required(); }
                profile = current.Value;
            }
            try
            {
                var response = await browser.Read(profile, link, token);
                lock (gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (current != profile) throw Required();
                    verified = true;
                    return response with { Identity = profile.ToString("N") };
                }
            }
            catch (LoginRequired)
            {
                lock (gate)
                {
                    if (current == profile)
                    {
                        pending = link;
                        Clear();
                    }
                }
                throw Required();
            }
        }
        finally { Release(); }
    }

    // Reopen 使用排他文件锁。先撤销业务绑定，再等本轮读取释放文件锁后回收专用环境。
    private void Release()
    {
        Guid? profile;
        lock (gate)
        {
            profile = retired;
            retired = null;
            busy.Release();
        }
        if (profile.HasValue) browser.Forget(profile.Value);
    }

    private void Clear()
    {
        var old = current;
        epoch++;
        current = null;
        verified = false;
        try
        {
            File.Delete(file);
            File.Delete(file + ".new");
        }
        finally
        {
            if (old.HasValue)
            {
                retired = old;
                if (busy.Wait(0)) Release();
            }
        }
    }

    public void Logout() { lock (gate) { pending = null; Clear(); } }
}

public sealed class DingTalkSource(IEnumerable<DingTalkAccount> accounts) : IDingSource
{
    private readonly Dictionary<DingKind, DingTalkAccount> providers = accounts.ToDictionary(a => a.Kind);
    public bool Current(string identity) => providers.Values.Any(a => a.Current(identity));

    public Task<DingPage> Read(DingLink link, string? cursor, CancellationToken ct)
    {
        if (cursor != null || !providers.TryGetValue(link.Kind, out var account))
            throw new InvalidDataException("此类钉钉入口尚未完成授权验证。");
        return account.Read(link, ct);
    }
}
