using System.Text.RegularExpressions;
using System.Web;
using VideoDownload.Providers.NetEase;

namespace VideoDownload.Providers.Open163;

public sealed class OpenSite(OpenAccount account, CourseTransfer transfer) : CourseSite(account, transfer)
{
    private protected override string Kind => "free";
    private protected override Uri Referer => new("https://open.163.com/");
    private static bool IsId(string? value) => value != null && Regex.IsMatch(value, @"\A[A-Za-z0-9_]{1,64}\z");
    private protected override bool ValidIds(string course, string item) => IsId(course) && IsId(item);

    private protected override CourseInput? Parse(Uri uri)
    {
        var query = HttpUtility.ParseQueryString(uri.Query);
        var pid = (uri.IdnHost, uri.AbsolutePath) switch
        {
            ("open.163.com", "/newview/movie/free") => query["pid"],
            ("c.open.163.com", "/mob/video.htm") or
            ("m.open.163.com", "/mobile/free/gb/video") => query["plid"],
            _ => null
        };
        var mid = query["mid"];
        if (!IsId(pid) || mid != null && !IsId(mid))
            return null;
        return new(pid!, mid, $"https://open.163.com/newview/movie/free?pid={pid}" +
            (mid == null ? "" : "&mid=" + mid));
    }

    private protected override async Task<Course> ReadCourse(string course, CancellationToken ct)
    {
        var uri = new Uri($"https://c.open.163.com/open/mob/movie/list.do?plid={course}");
        var response = JsonNode.Parse(await account.Request(uri, Referer, null, ct));
        string code = response?["code"]?.ToString() ?? "";
        if (code == "401" || response?["message"]?.ToString().Contains("登录") == true)
            throw new LoginRequired("请登录网易公开课后读取这门课程。", Id);
        if (code == "404")
            throw new InvalidDataException("公开课不存在或已下架。");
        if (code == "403")
            throw new InvalidOperationException("当前账号无权访问该课程。");
        if (code != "200" || response?["data"] is not JsonObject data || data["videoList"] is not JsonArray videos)
            throw new InvalidDataException("公开课未返回有效的分集列表。");
        var title = data["title"]?.ToString() ?? $"公开课 {course}";
        List<Lesson> lessons = [];
        foreach (var item in videos)
        {
            if (item?["mid"]?.ToString() is not string mid || !IsId(mid) || item["plid"]?.ToString() != course)
                throw new InvalidDataException("分集归属异常，请重新核对课程。");
            List<StreamChoice> choices = [];
            foreach (var (label, quality) in new[] { ("Sd", 1), ("Hd", 2), ("Shd", 3) })
            foreach (var format in new[] { "mp4", "m3u8" })
            {
                var prefix = format + label;
                if (!Uri.TryCreate(item[prefix + "Url"]?.ToString(), UriKind.Absolute, out var address))
                    continue;
                long.TryParse(item[prefix + "Size"]?.ToString(), out var size);
                choices.Add(new(quality, CourseHttp.Asset(address), format == "m3u8", size > 0 ? size : null));
            }
            long.TryParse(item["mLength"]?.ToString(), out var seconds);
            lessons.Add(new(mid, item["title"]?.ToString() ?? mid, seconds, [..choices],
                choices.Count == 0 ? "需要核对访问权限" : null));
        }
        return new(title, [new("", title, lessons)]);
    }

    private protected override Task<Lesson> Sources(string course, Lesson lesson, CancellationToken ct)
    {
        if (lesson.Choices.Length > 0)
            return Task.FromResult(lesson);
        if (account.Account == null)
            throw new LoginRequired("当前分集没有访客地址，请登录后复查。", Id);
        throw new InvalidOperationException("当前账号未获得此分集的可保存地址。");
    }
}
