using System.Net;
using VideoDownload.Providers.NetEase;

namespace VideoDownload.Providers.Open163;

public sealed class OpenAccount : CourseAccount
{
    public OpenAccount(CourseHttp http, LocalData data) : base(http, data, "open163") => Restore();
    public override string Name => "网易公开课";
    protected override Uri Alternate => new("https://open.163.com/");
    protected override Uri LoginUri => new("https://open.163.com/special/login_common?ispc=1&curl=https%3A%2F%2Fopen.163.com%2F");
    private static readonly Uri Status = new("https://c.open.163.com/member/loginStatus.do");
    protected override Uri[] SessionUris => [Status, new("https://open.163.com/"),
        new("https://c.open.163.com/open/mob/movie/list.do")];

    protected override async Task<string?> Verify(CookieContainer jar, CancellationToken ct)
    {
        var root = JsonNode.Parse(await Get(Status, jar, ct)) as JsonObject;
        if (root?["code"]?.ToString() is "400" or "401")
            return null;
        if (root?["code"]?.ToString() == "200")
        {
            var user = root["loginUser"] as JsonObject ?? root["data"] as JsonObject ?? root;
            if (new[] { "userName", "userId", "uid", "id", "loginUser" }
                .Any(key => user[key] is JsonValue value && value.ToString() is not ("" or "0" or "false")))
                return user["nickName"]?.ToString() is { Length: > 0 } name ? name : "已登录";
        }
        throw new InvalidDataException("暂时无法确认公开课账号。");
    }
}
