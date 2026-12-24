using System.Text.Json.Serialization;

namespace VideoDownload.Infrastructure.Extraction;

/// <summary>由专属适配器提供固定提取器和元数据路径。每个前缀必须包含 HTTPS 主机及路径。</summary>
public sealed record ExtractionScope(string Extractor, string[] MetadataPrefixes)
{
    [JsonIgnore] public bool UseLocalSystemProxy { get; init; }
    public bool AllowScriptRuntime { get; init; }
}

public sealed record ToolVersions(string Resolver, string Scripts, string Python, string Node);
public sealed record MediaSummary(string Id, string? Title);
public sealed record MediaPage(MediaSummary[] Items, int? Next, string? Title = null);
public sealed record PlaybackItem(string Id, string Title, double? Duration, string State, PlaybackTrack[] Tracks);

// 临时地址不得进入工作区、异常和诊断记录。只传送适配器可能需要的字段。
public sealed class PlaybackTrack
{
    public required Uri Address { get; init; }
    public Uri? ManifestAddress { get; init; }
    public required string Protocol { get; init; }
    public required string Video { get; init; }
    public required string Audio { get; init; }
    public required bool Protected { get; init; }
    public string? Language { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public double? Fps { get; init; }
    public long? Bytes { get; init; }
    public string? UserAgent { get; init; }
}

public interface IMediaExtractor
{
    Task<ToolVersions> Probe(CancellationToken ct);
    Task<PlaybackItem> Item(ExtractionScope scope, Uri page, CancellationToken ct);
    Task<MediaPage> Page(ExtractionScope scope, Uri page, int offset, int count, CancellationToken ct);
}

public enum ExtractionError
{
    Missing, Integrity, Version, InvalidData, Blocked, Unsupported, Failed, Timeout, Limit,
    Restricted, Challenge, Password, Embedding, Team, Unverified, RateLimited, Network, Unavailable, NotVideo
}

public sealed class ExtractionException(ExtractionError error) : Exception(error switch
{
    ExtractionError.Missing => "未安装指定版本的解析工具或运行环境。",
    ExtractionError.Integrity => "解析组件摘要与发行清单不符。",
    ExtractionError.Version => "解析组件或协议版本不兼容。",
    ExtractionError.InvalidData => "解析结果格式异常。",
    ExtractionError.Blocked => "请求超出当前站点允许的解析范围。",
    ExtractionError.Unsupported => "当前入口没有支持的媒体候选。",
    ExtractionError.Restricted => "此内容需要有访问权限的账号。",
    ExtractionError.Unavailable => "当前内容暂时无法浏览，请确认官网可访问后重新粘贴有效分享链接。",
    ExtractionError.NotVideo => "当前仅支持视频笔记，暂不支持图文笔记。",
    ExtractionError.Challenge => "站点要求人机验证，请在官网确认访问状态或稍后再试。",
    ExtractionError.RateLimited => "站点限制了请求频率，请稍后再试。",
    ExtractionError.Network => "解析网络连接失败，请稍后重试。",
    ExtractionError.Password => "该视频需要独立密码，当前入口不支持密码授权。",
    ExtractionError.Embedding => "该视频限制嵌入来源，当前入口不支持。",
    ExtractionError.Team => "该视频要求团队权限，当前入口不支持团队授权。",
    ExtractionError.Unverified => "解析工具未确认本站身份，请在设置中重新登录或检查工具版本。",
    ExtractionError.Timeout => "资源解析超时，请稍后重试。",
    ExtractionError.Limit => "解析数据超出限制。",
    _ => "解析进程失败，请检查工具与网络。"
})
{
    public ExtractionError Error { get; } = error;
}

/// <summary>解析层仅返回候选。是否可下载、选择哪组轨道由站点策略决定。</summary>
public sealed class MediaExtractor(IExtractionChannel channel) : IMediaExtractor
{
    // 仅本次请求可使用的站点授权。不向 IMediaExtractor、Core 或调用进程的命令行暴露。
    private readonly SiteGrant? grant;
    internal MediaExtractor(IExtractionChannel channel, SiteGrant grant) : this(channel) => this.grant = grant;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = 12
    };

    public async Task<ToolVersions> Probe(CancellationToken ct)
    {
        var tools = await Read<ToolVersions>("probe", null, null, 0, 0, ct);
        if (!WheelSet.ValidVersions(tools.Resolver, tools.Scripts)
            || tools.Python?.StartsWith("3.13.", StringComparison.Ordinal) != true
            || tools.Node?.StartsWith("v24.", StringComparison.Ordinal) != true)
            throw new ExtractionException(ExtractionError.Version);
        return tools;
    }

    public async Task<PlaybackItem> Item(ExtractionScope scope, Uri page, CancellationToken ct)
    {
        var item = await Read<PlaybackItem>("item", scope, page, 0, 0, ct);
        if (!Valid(item.Id) || !Valid(item.Title) || item.Duration is < 0 or double.PositiveInfinity
            || !Valid(item.State) || item.Tracks is not { Length: <= 512 })
            throw new ExtractionException(ExtractionError.InvalidData);
        if (item.Tracks.Length == 0)
            throw new ExtractionException(ExtractionError.Unsupported);
        foreach (var track in item.Tracks)
            if (track == null || !Secure(track.Address) || track.ManifestAddress != null && !Secure(track.ManifestAddress)
                || !Valid(track.Protocol)
                || !Valid(track.Video) || !Valid(track.Audio) || track.Bytes < 0
                || track.Width < 0 || track.Height < 0 || track.Fps is < 0 or double.PositiveInfinity
                || track.UserAgent?.Any(char.IsControl) == true)
                throw new ExtractionException(ExtractionError.InvalidData);
        return item;
    }

    internal Task<string> Identity(ExtractionScope scope, Uri page, CancellationToken ct) =>
        grant == null ? throw new ExtractionException(ExtractionError.Blocked) :
            Read<string>("identity", scope, page, 0, 0, ct);

    public async Task<MediaPage> Page(ExtractionScope scope, Uri page, int offset, int count, CancellationToken ct)
    {
        if (offset is < 0 or > 10000 || count is < 1 or > 100)
            throw new ExtractionException(ExtractionError.Limit);
        var result = await Read<MediaPage>("page", scope, page, offset, count, ct);
        if (result.Title is { Length: > 4096 } || result.Items == null || result.Items.Length > count
            || result.Items.Any(i => i == null || !Valid(i.Id) || i.Title is { Length: > 4096 })
            || result.Next is { } next && (next != offset + result.Items.Length || next <= offset))
            throw new ExtractionException(ExtractionError.InvalidData);
        return result;
    }

    private static bool Valid(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 4096;

    private static bool Secure(Uri? uri) => uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true,
        IsLoopback: false, UserInfo.Length: 0, HostNameType: UriHostNameType.Dns };

    private async Task<T> Read<T>(string op, ExtractionScope? scope, Uri? page, int offset, int count, CancellationToken ct)
        where T : class
    {
        ct.ThrowIfCancellationRequested();
        if (op != "probe" && (scope == null || !Valid(scope.Extractor) || !Secure(page)
            || scope.MetadataPrefixes is not { Length: > 0 and <= 32 }
            || scope.MetadataPrefixes.Any(p => !Uri.TryCreate(p, UriKind.Absolute, out var u) || !Secure(u)
                || u.AbsolutePath == "/" || u.Query != "" || u.Fragment != "")
            || !scope.MetadataPrefixes.Any(p => p.EndsWith('/')
                ? page!.AbsoluteUri.StartsWith(p, StringComparison.Ordinal)
                : page!.GetLeftPart(UriPartial.Path) == p)))
            throw new ExtractionException(ExtractionError.Blocked);

        var localPort = scope?.UseLocalSystemProxy == true ? Network.LocalProxy.For(page!)?.Port : null;
        var request = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, op, scope, page, offset, count, localPort }, Json);
        if (request.Length > 16384)
            throw new ExtractionException(ExtractionError.Limit);
        if (grant != null)
            request = grant.Bind(request, scope, page);
        byte[] bytes;
        try { bytes = await channel.Exchange(request, ct); }
        finally { if (grant != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(request); }
        ct.ThrowIfCancellationRequested();
        try
        {
            using var doc = JsonDocument.Parse(bytes, new() { MaxDepth = 12 });
            var root = doc.RootElement;
            if (root.GetProperty("version").GetInt32() != 1)
                throw new ExtractionException(ExtractionError.Version);
            if (root.GetProperty("op").GetString() != op)
                throw new ExtractionException(ExtractionError.InvalidData);
            if (root.TryGetProperty("error", out var error))
                throw new ExtractionException(error.GetString() switch
                {
                    "blocked" => ExtractionError.Blocked,
                    "unsupported" => ExtractionError.Unsupported,
                    "restricted" => ExtractionError.Restricted,
                    "unavailable" => ExtractionError.Unavailable,
                    "not_video" => ExtractionError.NotVideo,
                    "challenge" => ExtractionError.Challenge,
                    "rate_limited" => ExtractionError.RateLimited,
                    "network" => ExtractionError.Network,
                    "password" => ExtractionError.Password,
                    "embedding" => ExtractionError.Embedding,
                    "team" => ExtractionError.Team,
                    "unverified" => ExtractionError.Unverified,
                    "version" => ExtractionError.Version,
                    "limit" => ExtractionError.Limit,
                    _ => ExtractionError.Failed
                });
            return root.GetProperty("data").Deserialize<T>(Json) ?? throw new JsonException();
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new ExtractionException(ExtractionError.InvalidData);
        }
    }
}
