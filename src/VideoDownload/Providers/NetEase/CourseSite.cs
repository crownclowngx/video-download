using System.Net;
using System.Text.RegularExpressions;

namespace VideoDownload.Providers.NetEase;

internal record CourseInput(string Course, string? Item, string Source);
internal record StreamChoice(int Level, Uri Uri, bool Hls, long? Size);
internal record Lesson(string Id, string Title, long Seconds, StreamChoice[] Choices, string? Note = null);
internal record Chapter(string Id, string Title, List<Lesson> Lessons);
internal record Course(string Title, List<Chapter> Chapters);

public abstract class CourseSite(CourseAccount account, CourseTransfer transfer) : ISite
{
    public string Id => account.Site;
    public string Name => account.Name;
    private static readonly OutputProfile Profile = new("course-mp4-v1",
        Media: new MediaProfile([new(MediaMode.VideoAndAudio)]));
    private static readonly string[] Labels = ["", "标清", "高清", "超清"];
    private readonly SemaphoreSlim reading = new(1, 1);
    private readonly Dictionary<string, (long Identity, DateTime Time, Course Data)> cache = [];

    private protected abstract string Kind { get; }
    private protected abstract Uri Referer { get; }
    private protected abstract CourseInput? Parse(Uri uri);
    private protected abstract Task<Course> ReadCourse(string course, CancellationToken ct);
    private protected virtual Task<Lesson> Sources(string course, Lesson lesson, CancellationToken ct) =>
        Task.FromResult(lesson);

    private CourseInput? ParseLink(string input) =>
        !input.Any(char.IsWhiteSpace) && Uri.TryCreate(input, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && uri.UserInfo == "" && uri.IsDefaultPort ? Parse(uri) : null;
    public bool Matches(string input) => ParseLink(input) != null;

    public IEnumerable<string> ExtractInputs(string text) =>
        Regex.Matches(text, @"https?://[^\s<>""'，。；！、【】（）]+", RegexOptions.IgnoreCase)
            .Select(m => m.Value.TrimEnd('.', ',', ')', ']', ';')).Where(Matches);

    private async Task<Course> CatalogData(string course, bool refresh, CancellationToken ct)
    {
        await reading.WaitAsync(ct);
        try
        {
            var identity = account.Version;
            if (!refresh && cache.TryGetValue(course, out var item) && item.Identity == identity
                && DateTime.UtcNow - item.Time < TimeSpan.FromMinutes(2))
                return item.Data;
            var data = await ReadCourse(course, ct);
            if (identity != account.Version)
                throw new InvalidOperationException("账号已变化，请重新读取目录。");
            if (data.Chapters.SelectMany(c => c.Lessons).GroupBy(l => l.Id).Any(g => g.Count() > 1))
                throw new InvalidDataException("同一课时出现多次，请重新核对课程。");
            if (data.Chapters.All(c => c.Lessons.Count == 0))
                throw new InvalidDataException("课程暂无可识别的视频。");
            if (cache.Count >= 16)
                cache.Clear();
            cache[course] = (identity, DateTime.UtcNow, data);
            return data;
        }
        finally { reading.Release(); }
    }

    public async Task<Catalog> Resolve(string input, CancellationToken token)
    {
        var entry = ParseLink(input) ?? throw new InvalidOperationException("课程地址无效。");
        string prefix = $"{Id}/{Kind}/{entry.Course}";
        var course = await CatalogData(entry.Course, true, token);
        Course? initial = course;
        var root = new Node(prefix, course.Title)
        {
            Folder = "course",
            RefreshOnIdentityChange = true,
            LoadPage = async ct =>
            {
                var data = initial ?? await CatalogData(entry.Course, true, ct);
                initial = null;
                return new(Nodes(data));
            }
        };
        await root.Expand(token);
        var target = root;
        List<Scope> scopes = [];
        if (entry.Item != null)
        {
            target = root.Walk().SingleOrDefault(n => n.File?.Key == Key(entry.Item))
                ?? throw new InvalidOperationException("未找到链接指定的课时，请核对链接或重新选择。");
            scopes.Add(new("当前课时", target.Id));
            var parent = root.Children.FirstOrDefault(c => c.Children.Contains(target));
            if (parent != null)
                scopes.Add(new("当前章", parent.Id));
        }
        scopes.Add(new("整门课程", root.Id));
        List<FolderRule> folders = [new("course", "课程目录")];
        if (root.Children.Any(c => c.Folder == "chapter"))
            folders.Add(new("chapter", "章节目录"));
        return new(Id, course.Title, entry.Source, null, root, target.Id, [target.Id], [..scopes], [..folders]);

        string Key(string item) => $"v1/{Kind}/{entry.Course}/{item}/video";

        List<Node> Nodes(Course data)
        {
            List<Node> nodes = [];
            int number = 0;
            foreach (var chapter in data.Chapters)
            {
                var group = new Node($"{prefix}/{chapter.Id}", chapter.Title) { Folder = "chapter" };
                if (chapter.Id != "")
                    nodes.Add(group);
                foreach (var lesson in chapter.Lessons)
                {
                    var key = Key(lesson.Id);
                    var file = new Resource(Id, key, "视频", "mp4", $"{entry.Course}/{lesson.Id}",
                        chapter.Id == "" ? "集" : "课时", "video") { Profile = Profile };
                    (chapter.Id == "" ? nodes : group.Children).Add(new($"{group.Id}/{lesson.Id}", lesson.Title)
                    {
                        File = file, Number = (++number).ToString("D2"), Note = lesson.Note
                    });
                }
            }
            return nodes;
        }
    }

    private protected abstract bool ValidIds(string course, string item);

    private async Task<(Lesson Lesson, StreamChoice Choice)> Pick(ResourceRef file, Options options,
        bool refresh, CancellationToken ct)
    {
        var key = file.Key.Split('/');
        if (file.Site != Id || key.Length != 5 || key[0] != "v1" || key[1] != Kind || key[4] != "video"
            || !ValidIds(key[2], key[3]))
            throw new InvalidDataException("课程引用无效，请重新解析。");
        var limit = options.Media?.QualityLimit ?? 0;
        if (limit is < 0 or > 3 || options.Format != "" ||
            options.Media != null && options.Media != new MediaOptions(QualityLimit: limit))
            throw new InvalidOperationException("视频规格已变化，请重新选择。");
        var version = account.Version;
        var course = await CatalogData(key[2], refresh, ct);
        var item = course.Chapters.SelectMany(c => c.Lessons).SingleOrDefault(l => l.Id == key[3])
            ?? throw new InvalidOperationException("当前账号的课程中已找不到此课时。");
        var lesson = await Sources(key[2], item, ct);
        if (version != account.Version)
            throw new InvalidDataException("账号已变化，请重新核对视频。");
        var choice = lesson.Choices.Where(c => limit == 0 || c.Level <= limit)
            .OrderByDescending(c => c.Level).ThenBy(c => c.Hls).FirstOrDefault();
        if (choice == null)
            throw new InvalidOperationException("所选画质上限内没有可保存的视频，请调整画质。");
        return (lesson, choice);
    }

    public async Task<Availability> Inspect(Resource file, Options options, CancellationToken token)
    {
        try
        {
            var (lesson, choice) = await Pick(file.Reference, options, false, token);
            var levels = lesson.Choices.Select(c => c.Level).Distinct().OrderDescending()
                .Select(level => new MediaQualityChoice(level, Labels[level])).ToArray();
            return new(Bytes: choice.Size, Extension: "mp4", Estimated: true,
                TemporaryBytes: choice.Hls ? choice.Size ?? 0 : 0, Media: new(Qualities: levels));
        }
        catch (InvalidOperationException e) { return new(Access.Denied, e.Message); }
    }

    public async Task Download(Output output, string work, bool allowRestart, IProgress<Transfer> progress,
        CancellationToken token)
    {
        if (!Path.GetExtension(output.Path).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("视频后缀已变化，请重新选择。");
        for (int retry = 0; ; retry++)
        {
            var (lesson, choice) = await Pick(output.File, output.Options, retry > 0, token);
            try
            {
                await transfer.Save(output, work, Referer, choice, lesson.Seconds, allowRestart && retry == 0, progress, token);
                return;
            }
            catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                or HttpStatusCode.NotFound)
            {
                if (retry == 0)
                    continue;
                if (e.StatusCode == HttpStatusCode.Unauthorized)
                    throw new LoginRequired("登录已失效，请重新登录。", Id);
                throw new InvalidOperationException("刷新后媒体地址仍不可用，请核对访问权限。");
            }
        }
    }
}
