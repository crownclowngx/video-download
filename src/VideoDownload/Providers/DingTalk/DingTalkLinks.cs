using System.Security.Cryptography;
using System.Text;
using System.Web;

namespace VideoDownload.Providers.DingTalk;

public enum DingKind { Live, Drive, Meeting, Minutes }

// 这里只保留对象编号。原始分享串和临时访问参数不能进入收藏或文件引用。
public sealed record DingLink(DingKind Kind, string Id, string Parent = "", string Target = "")
{
    public string Source => Kind switch
    {
        DingKind.Live => $"https://n.dingtalk.com/dingding/live-room/index.html?roomId={Parent}&liveUuid={Id}",
        DingKind.Drive => $"https://qr.dingtalk.com/page/yunpan?route=previewDentry&spaceId={Parent}&fileId={Id}&type=file"
            + (Target == "" ? "" : "&version=" + Target),
        DingKind.Minutes => $"https://shanji.dingtalk.com/app/transcribes/{Id}",
        DingKind.Meeting => $"dingtalk:meeting/{Id}" + (Target == "" ? "" : "/" + Target),
        _ => throw Invalid()
    };

    internal static bool Valid(string s) => s.Length is > 0 and <= 200 &&
        s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    internal static InvalidDataException Invalid() => new("钉钉链接或资源标识不完整，请重新复制对应的分享链接。");

    private static bool Web(string input, out Uri uri)
    {
        uri = null!;
        if (input.Length > 4096 || input.Contains('\\') || input.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            || input.Contains("/../") || input.Contains("/./") || input.Contains("%2e", StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(input, UriKind.Absolute, out var u) || u is not
            { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 }) return false;
        uri = u;
        return (u.IdnHost, u.AbsolutePath.TrimEnd('/')) switch
        {
            ("n.dingtalk.com", "/dingding/live-room/index.html") => true,
            ("h5.dingtalk.com", "/group-live-share/index.htm") => true,
            ("shanji.dingtalk.com", var p) => p.StartsWith("/app/transcribes/", StringComparison.Ordinal),
            ("qr.dingtalk.com" or "www.dingtalk.com" or "dingtalk.com", "/page/yunpan") => true,
            ("alidocs.dingtalk.com", "/uni-preview") => true,
            ("meeting.dingtalk.com", "/record" or "/recording") => true,
            _ => false
        };
    }

    internal static bool Claims(string input) => Web(input, out _) ||
        input.StartsWith("dingtalk:meeting/", StringComparison.Ordinal) && !input.Any(char.IsWhiteSpace);

    public static DingLink Parse(string input)
    {
        if (input.StartsWith("dingtalk:meeting/", StringComparison.Ordinal))
        {
            var path = input.Split('/');
            if (path.Length is 2 or 3 && path.Skip(1).All(Valid))
                return new(DingKind.Meeting, path[1], Target: path.Length == 3 ? path[2] : "");
            throw Invalid();
        }
        if (!Web(input, out var uri)) throw Invalid();
        var values = HttpUtility.ParseQueryString(uri.Query);
        if (uri.Fragment.Length > 1 && uri.IdnHost is not ("n.dingtalk.com" or "h5.dingtalk.com"))
            throw Invalid();
        if (uri.Fragment.Length > 1)
        {
            var fragment = uri.Fragment[1..].Split('?', 2);
            if (fragment.Length == 2) values.Add(HttpUtility.ParseQueryString(fragment[1]));
            if (fragment[0].Trim('/').Split('/') is ["room", var room, "live", var live])
            {
                values.Add("roomId", room);
                values.Add("liveUuid", live);
            }
            else if (fragment[0].Trim('/') is not ("" or "live")) throw Invalid();
        }

        string One(params string[] keys)
        {
            var ids = keys.SelectMany(k => values.GetValues(k) ?? []).Distinct(StringComparer.Ordinal).ToArray();
            return ids is [var id] && Valid(id) ? id : throw Invalid();
        }
        switch (uri.IdnHost)
        {
            case "n.dingtalk.com" or "h5.dingtalk.com":
                return new(DingKind.Live, One("liveUuid"), One("roomId"));
            case "shanji.dingtalk.com":
                var segments = uri.AbsolutePath.Trim('/').Split('/');
                return segments is ["app", "transcribes", var record] && Valid(record)
                    && (values.GetValues("taskUuid") == null || One("taskUuid") == record)
                    ? new(DingKind.Minutes, record) : throw Invalid();
            case "meeting.dingtalk.com":
                return new(DingKind.Meeting, One("conferenceId"), Target:
                    values.GetValues("recordId") == null ? "" : One("recordId"));
            default:
                if (((uri.IdnHost != "alidocs.dingtalk.com" || values["route"] != null)
                    && values["route"] != "previewDentry") || values["type"] is not (null or "file"))
                    throw Invalid();
                return new(DingKind.Drive, One("fileId", "cloudSpaceDentryId", "dentryId"),
                    One("spaceId", "cloudSpaceSpaceId"), values.GetValues("version") == null ? "" : One("version"));
        }
    }
}

// 会议的一个录制段可以有独立媒体。会话标识不参与跨进程定位。
internal sealed record DingKey(DingLink Link, string Scope, string Record, string Media, string Version)
{
    internal string Value => string.Join(':', "v1", Link.Kind.ToString().ToLowerInvariant(), Link.Parent,
        Link.Id, Scope, Record, Media, Version);

    internal static DingKey Parse(ResourceRef file)
    {
        if (file.Site != DingTalkSite.SiteId || file.Key.Length > 1500 ||
            file.Key.Split(':') is not ["v1", var type, var parent, var id, var scope,
                var record, var media, var version] || !new[] { id, scope, record, media, version }.All(DingLink.Valid))
            throw DingLink.Invalid();
        var kind = type switch
        {
            "live" => DingKind.Live,
            "drive" => DingKind.Drive,
            "meeting" => DingKind.Meeting,
            "minutes" => DingKind.Minutes,
            _ => throw DingLink.Invalid()
        };
        if (kind is DingKind.Live or DingKind.Drive ? !DingLink.Valid(parent) : parent != "")
            throw DingLink.Invalid();
        var target = kind switch { DingKind.Meeting => record, DingKind.Drive => version, _ => "" };
        return new(new(kind, id, parent, target), scope, record, media, version);
    }
}
