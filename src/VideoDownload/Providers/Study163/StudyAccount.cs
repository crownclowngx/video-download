using System.Net;
using System.Text.RegularExpressions;
using VideoDownload.Providers.NetEase;

namespace VideoDownload.Providers.Study163;

public sealed class StudyAccount : CourseAccount
{
    public StudyAccount(CourseHttp http, LocalData data) : base(http, data, "study163") => Restore();
    public override string Name => "网易云课堂";
    protected override Uri LoginUri => new("https://study.163.com/member/login.htm");
    protected override Uri[] SessionUris => [new("https://study.163.com/"),
        new("https://study.163.com/dwr/call/plaincall/"), new("https://vod.study.163.com/eds/api/v1/vod/video")];

    protected override async Task<string?> Verify(CookieContainer jar, CancellationToken ct)
    {
        var html = await Get(SessionUris[0], jar, ct);
        var match = Regex.Match(html, """window\.webUser\s*=\s*(\{[^;]*?\})\s*;""", RegexOptions.Singleline);
        if (match.Success)
        {
            var user = JsonNode.Parse(match.Groups[1].Value);
            if (long.TryParse(user?["id"]?.ToString(), out var id) && id > 0)
                return user?["nickName"]?.ToString() is { Length: > 0 } name ? name : "已登录";
        }
        if (html.Contains("j-nav-login") || Regex.IsMatch(html, @"window\.webUser\s*=\s*null"))
            return null;
        throw new InvalidDataException("暂时无法确认云课堂账号。");
    }
}
