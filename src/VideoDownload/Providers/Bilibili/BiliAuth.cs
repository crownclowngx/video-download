using System.Security.Cryptography;
using System.Text;
using QRCoder;

namespace VideoDownload.Providers.Bilibili;

/// <summary>
/// 一个站点实例管理一份当前身份。Windows 使用 DPAPI 绑定到当前系统用户，
/// 其他平台只保留进程内会话。二维码和轮询标识均不写入工作区。
/// </summary>
public sealed class BiliAuth : IAuthProvider
{
    private const string Passport = "https://passport.bilibili.com/x/passport-login/web/qrcode/";
    private readonly BiliApi api;
    private readonly string path;
    private readonly object identity = new();
    private long generation;
    public string Name => "哔哩哔哩";
    public string Site => "bili";
    public string Method => "扫码登录";
    public string? Account { get; private set; }

    public BiliAuth(BiliApi api, LocalData local)
    {
        this.api = api;
        path = local.Location("bili.session");
        if (OperatingSystem.IsWindows() && File.Exists(path))
        {
            try
            {
                api.Cookie = Encoding.UTF8.GetString(
                    ProtectedData.Unprotect(
                        File.ReadAllBytes(path),
                        null,
                        DataProtectionScope.CurrentUser
                    )
                );
                Account = "等待验证";
            }
            catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// 向账号接口核对身份。明确未登录返回空值，网络或格式异常交给调用方重试。
    /// </summary>
    private async Task<string?> Verify(string cookie, CancellationToken ct)
    {
        var nav = await api.Raw("/x/web-interface/nav", ct, cookie);
        if (nav.N("code") == -101)
            return null;
        if (nav.N("code") != 0 || nav["data"]?["isLogin"] == null)
            throw new InvalidOperationException("暂时无法验证账号，请稍后重试。");
        return nav["data"].Flag("isLogin") ? nav["data"].S("uname") : null;
    }

    /// <summary>
    /// 验证启动时恢复或当前使用的会话。明确退出后返回 false，网络异常交给调用者显示或重试。
    /// 验证提交结果前再次核对会话代次和 Cookie，避免晚到的旧验证清掉新会话。
    /// </summary>
    public async Task<bool> Validate(CancellationToken token)
    {
        string cookie;
        long attempt;
        lock (identity)
        {
            cookie = api.Cookie;
            attempt = generation;
        }
        if (cookie == "")
            return false;
        var name = await Verify(cookie, token);
        // 启动验证可能晚于用户退出或切换账号，旧请求不能覆盖新的身份。
        lock (identity)
        {
            if (attempt != generation || cookie != api.Cookie)
                return Account != null;
            if (name == null)
                Logout();
            else
                Account = name;
            return name != null;
        }
    }

    /// <summary>
    /// 清除本机凭据和内存会话，不删除已创建任务及历史记录。
    /// </summary>
    public void Logout()
    {
        lock (identity)
        {
            generation++;
            File.Delete(path);
            api.Cookie = "";
            Account = null;
        }
    }

    /// <summary>
    /// 生成临时二维码并等待手机确认。扫描与授权是两个阶段，收到成功码后还须验证新身份。
    /// 任何一次取消或超时都结束本轮等待，重试时重新生成二维码。
    /// </summary>
    public async Task Login(IProgress<LoginStep> steps, CancellationToken token)
    {
        long attempt;
        lock (identity)
            attempt = ++generation;
        var raw = await api.Client.GetStringAsync(Passport + "generate", token);
        var info = JsonNode.Parse(raw)?["data"];
        var url = info.S("url");
        var key = info.S("qrcode_key");
        if (url.Length == 0 || key.Length == 0)
            throw new InvalidOperationException("二维码获取失败，请刷新。");
        using var code = QRCodeGenerator.GenerateQrCode(url, QRCodeGenerator.ECCLevel.M);
        using var png = new PngByteQRCode(code);
        steps.Report(new("请打开哔哩哔哩客户端扫一扫", png.GetGraphic(6)));
        for (int i = 0; i < 90; i++)
        {
            await Task.Delay(2000, token);
            using var response = await api.Client.GetAsync(
                Passport + "poll?qrcode_key=" + Uri.EscapeDataString(key),
                token
            );
            response.EnsureSuccessStatusCode();
            var result = JsonNode.Parse(await response.Content.ReadAsStringAsync(token))?["data"];
            switch (result.S("code"))
            {
                case "86101":
                    continue;
                case "86090":
                    steps.Report(new("已扫码，请在手机上确认"));
                    continue;
                case "86038":
                    throw new InvalidOperationException("二维码已过期，请刷新。");
                case "0":
                    break;
                default:
                    throw new InvalidOperationException("扫码验证失败，请重试。");
            }
            steps.Report(new("正在验证身份…"));
            // 先在局部变量中收集候选凭据。确认账号有效且会话未取消后再写入本机与共享客户端。
            if (!response.Headers.TryGetValues("Set-Cookie", out var headers))
                break;
            var cookie = string.Join("; ", headers.Select(h => h.Split(';')[0]));
            var name = await Verify(cookie, token);
            if (name == null)
                break;
            // 会话代次和持久化共享一个临界区，避免取消、退出和旧扫码返回交叉写入。
            lock (identity)
            {
                token.ThrowIfCancellationRequested();
                if (attempt != generation)
                    throw new OperationCanceledException("登录会话已被替换。");
                if (OperatingSystem.IsWindows())
                    LocalData.Atomic(
                        path,
                        ProtectedData.Protect(
                            Encoding.UTF8.GetBytes(cookie),
                            null,
                            DataProtectionScope.CurrentUser
                        )
                    );
                api.Cookie = cookie;
                Account = name;
            }
            return;
        }
        throw new InvalidOperationException("本次登录未完成，请刷新二维码。");
    }
}
