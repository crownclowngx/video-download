using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using VideoDownload.Providers.NetEase;

namespace VideoDownload.Providers.Study163;

public sealed class StudySite(StudyAccount account, CourseTransfer transfer) : CourseSite(account, transfer)
{
    private protected override string Kind => "course";
    private protected override Uri Referer => new("https://study.163.com/");
    private static bool Numeric(string? id) => id is { Length: > 0 and <= 20 } && id.All(char.IsAsciiDigit);
    private protected override bool ValidIds(string course, string item) => Numeric(course) && Numeric(item);

    private protected override CourseInput? Parse(Uri uri)
    {
        if (uri.IdnHost != "study.163.com" || !uri.AbsolutePath.StartsWith("/course/"))
            return null;
        var query = HttpUtility.ParseQueryString(uri.Query);
        var match = Regex.Match(uri.AbsolutePath, @"^/course/introduction/([0-9]+)\.html?$");
        var cid = match.Success ? match.Groups[1].Value : query["courseId"];
        var fragment = HttpUtility.ParseQueryString(uri.Fragment.Split('?')[^1].TrimStart('#', '/'));
        var lid = query["lessonId"] ?? fragment["lessonId"] ?? query["lid"] ?? fragment["lid"];
        if (!Numeric(cid) || lid != null && !Numeric(lid)
            || query["courseId"] is string explicitId && explicitId != cid)
            return null;
        var source = $"https://study.163.com/course/introduction/{cid}.htm";
        return new(cid!, lid, lid == null ? source : source + "?lessonId=" + lid);
    }

    private static Uri CoursePage(string cid) => new($"https://study.163.com/course/courseMain.htm?courseId={cid}");

    private async Task<DwrDocument> Read(string course, string? lesson, CancellationToken ct)
    {
        var plan = lesson == null;
        var bean = plan ? "PlanNewBean" : "LessonLearnBean";
        var method = plan ? "getPlanCourseDetail" : "getVideoLearnInfo";
        var session = plan ? "38f97afbdacf48e29c03a5353313cfbe" : "daf511a9758c41adacac814525c5c769";
        string[] fields = [
            "callCount=1", "scriptSessionId=${scriptSessionId}190", "httpSessionId=" + session,
            "c0-scriptName=" + bean, "c0-methodName=" + method, "c0-id=0",
            "c0-param0=string:" + (lesson ?? course),
            plan ? "c0-param1=number:0\nc0-param2=null:null" : "c0-param1=string:" + course,
            "batchId=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        ];
        var endpoint = new Uri($"https://study.163.com/dwr/call/plaincall/{bean}.{method}.dwr");
        var raw = await account.Request(endpoint, CoursePage(course),
            new StringContent(string.Join('\n', fields), Encoding.UTF8, "text/plain"), ct);
        if (raw.Contains("请先登录") || raw.Contains("未登录"))
            throw new LoginRequired("请登录网易云课堂后重试。", Id);
        return new(raw);
    }

    private protected override async Task<Course> ReadCourse(string course, CancellationToken ct)
    {
        var doc = await Read(course, null, ct);
        var root = doc.Object(doc.CourseId);
        if (root.GetValueOrDefault("id") != course)
            throw new InvalidDataException("课程编号不一致。");
        if (root.GetValueOrDefault("fobiddenDownload") == "true" || root.GetValueOrDefault("forbiddenDownload") == "true")
            throw new InvalidOperationException("课程不允许下载。");
        List<Chapter> chapters = [];
        foreach (var chapter in doc.Children(root.GetValueOrDefault("chapterDtos")))
        {
            var cid = chapter.GetValueOrDefault("id");
            if (!Numeric(cid) || chapter.GetValueOrDefault("courseId") != course || chapters.Any(c => c.Id == cid))
                throw new InvalidDataException("章节归属不一致。");
            List<Lesson> lessons = [];
            foreach (var item in doc.Children(chapter.GetValueOrDefault("lessonDtos")))
            {
                if (item.GetValueOrDefault("type") != "2")
                    continue;
                var lid = item.GetValueOrDefault("id");
                if (!Numeric(lid) || item.GetValueOrDefault("chapterId") != cid)
                    throw new InvalidDataException("课时归属不一致。");
                long.TryParse(item.GetValueOrDefault("videoTime"), out var duration);
                lessons.Add(new(lid!, item.GetValueOrDefault("lessonName") ?? lid!, duration, []));
            }
            if (lessons.Count > 0)
                chapters.Add(new(cid!, chapter.GetValueOrDefault("name") ?? cid!, lessons));
        }
        return new(root.GetValueOrDefault("name") ?? course, chapters);
    }

    private protected override async Task<Lesson> Sources(string course, Lesson lesson, CancellationToken ct)
    {
        var document = await Read(course, lesson.Id, ct);
        var video = document.Records.SingleOrDefault(d => d.ContainsKey("signature") && d.ContainsKey("videoId"));
        if (document.Records.Any(d => d.GetValueOrDefault("learnable") == "false") ||
            video == null || !Numeric(video["videoId"]) || video["signature"] is "" or "null")
        {
            if (account.Account == null)
                throw new LoginRequired("请登录网易云课堂后核对课时权限。", Id);
            throw new InvalidOperationException("当前账号未获得该课时的完整访问权限。");
        }
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["videoId"] = video["videoId"], ["signature"] = video["signature"], ["clientType"] = "3"
        });
        var json = JsonNode.Parse(await account.Request(new("https://vod.study.163.com/eds/api/v1/vod/video"),
            CoursePage(course), form, ct));
        if (json?["code"]?.ToString() == "401")
            throw new LoginRequired("课时登录已过期。", Id);
        if (json?["code"]?.ToString() != "0" || json["result"]?["videos"] is not JsonArray streams)
            throw new InvalidDataException("无法取得云课堂视频信息。");
        List<StreamChoice> choices = [];
        foreach (var stream in streams)
        {
            if (stream?["format"]?.ToString() is not ("mp4" or "hls")
                || !Clear(stream["e"]) || !Clear(stream["secondaryEncrypt"]) || !Clear(stream["encrypt"])
                || !string.IsNullOrEmpty(stream["k"]?.ToString())
                || !int.TryParse(stream["quality"]?.ToString(), out var quality) || quality is < 1 or > 3
                || !Uri.TryCreate(stream["videoUrl"]?.ToString(), UriKind.Absolute, out var address))
                continue;
            long.TryParse(stream["size"]?.ToString(), out var size);
            choices.Add(new(quality, CourseHttp.Asset(address), stream["format"]!.ToString() == "hls",
                size > 0 ? size : null));
        }
        if (choices.Count == 0)
            throw new InvalidOperationException("课时受保护或没有支持的视频格式。");
        long.TryParse(video.GetValueOrDefault("duration"), out var seconds);
        return lesson with { Choices = [..choices], Seconds = lesson.Seconds > 0 ? lesson.Seconds : seconds };

        static bool Clear(JsonNode? flag) => flag == null || flag.ToString().ToLowerInvariant() is "false" or "0";
    }
}
