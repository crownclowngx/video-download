using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;

namespace VideoDownload.Providers.DingTalk;

public enum SaveRight { Unknown, Denied, Granted, Processing, NoVideo }

public sealed record DingVideo(string Record, string Media, string Version, string Title,
    SaveRight Right, Uri? Playlist = null, double Seconds = 0, long? Bytes = null)
{
    public override string ToString() => $"钉钉录像 ({Right})";
}

// Identity 仅用于中断恢复时隔离账号，Scope 表示资源归属。均不能作为访问凭证。
public sealed record DingPage(string Title, string Scope, string Identity, DingVideo[] Items, string? Next = null)
{
    public override string ToString() => $"钉钉目录 ({Items.Length})";
}

public interface IDingSource
{
    Task<DingPage> Read(DingLink link, string? cursor, CancellationToken ct);
    bool Current(string identity);
}

public sealed class DingTalkSite(IDingSource source, DingTalkTransfer transfer,
    MediaTools tools, IOutputStorage storage) : ISite
{
    public const string SiteId = "dingtalk";
    public string Id => SiteId;
    public string Name => "钉钉";
    public int? DefaultDownloadLimit => 1;
    public bool Matches(string input) => DingLink.Claims(input);
    public IEnumerable<string> ExtractInputs(string text) =>
        WebInputs.Candidates(text).Select(x => x.Input).Where(Matches);

    private static readonly OutputProfile[] Profiles = Enum.GetValues<DingKind>().Select(kind =>
        new OutputProfile("dingtalk-" + kind.ToString().ToLowerInvariant(), Media: new([
            new(MediaMode.VideoAndAudio, Containers: [new("mp4", "MP4", "mp4")])
        ]))).ToArray();

    internal static string Title(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 180 || value.Any(char.IsControl)
            || value.Contains("://") || value.Contains('=') || value.Contains('?')) return fallback;
        return value.Trim();
    }

    private static string? Reason(SaveRight right) => right switch
    {
        SaveRight.Granted => null,
        SaveRight.Denied => "当前账号没有保存此视频的权限。",
        SaveRight.Processing => "录像尚未生成，请稍后重试。",
        SaveRight.NoVideo => "此记录没有可下载的视频。",
        _ => "官网尚未确认此视频的保存权限。"
    };

    private static DingKey Key(DingLink link, DingPage page, DingVideo video)
    {
        if (link.Kind == DingKind.Drive && link.Target != "" && link.Target != video.Version) throw Changed();
        if (!new[] { video.Record, video.Media, video.Version }.All(DingLink.Valid))
            throw DingLink.Invalid();
        return new(link, DingLink.Hash(page.Scope), video.Record, video.Media, video.Version);
    }

    private void Check(string identity, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!source.Current(identity)) throw new InvalidOperationException("钉钉身份已变化，请重新核对。");
    }

    private async Task<DingPage> Page(DingLink link, string? cursor, CancellationToken ct)
    {
        var page = await source.Read(link, cursor, ct);
        Check(page.Identity, ct);
        if (string.IsNullOrWhiteSpace(page.Scope) || string.IsNullOrWhiteSpace(page.Identity)
            || page.Items.Length > 1000 || page.Next is { Length: 0 or > 2048 })
            throw new InvalidDataException("钉钉未确认资源归属或分页信息。");
        return page;
    }

    public async Task<Catalog> Resolve(string input, CancellationToken token)
    {
        var link = DingLink.Parse(input);
        bool meeting = link.Kind == DingKind.Meeting;
        string folder = "recordings";
        string rootId = "ding-" + DingLink.Hash((link with { Target = "" }).Source);
        // 先取标题确定保存目录，首页仍经 LoadPage 发布。刷新时不能重用这次读取。
        DingPage? initial = await Page(link, null, token);
        string title = Title(initial.Title, meeting ? "会议录制" : "钉钉视频");
        string scope = initial.Scope;
        Node? target = null;
        var root = new Node(rootId, title)
        {
            Folder = meeting ? folder : null,
            RefreshOnIdentityChange = true,
            LoaderSite = DingTalkAccount.Authorization(link.Kind),
            LoadPage = ct => Load(null, null, [], 0, ct)
        };

        async Task<ChildPage> Load(string? cursor, string? owner, HashSet<string> visited,
            int offset, CancellationToken ct)
        {
            var page = Interlocked.Exchange(ref initial, null) ?? await Page(link, cursor, ct);
            Check(page.Identity, ct);
            if (owner != null && page.Identity != owner || scope != page.Scope)
                throw new InvalidDataException("钉钉账号或资源归属已变化，请重新打开。");
            if (link.Target != "" && meeting && page.Items.Count(x => x.Record == link.Target) > 1)
                throw new InvalidDataException("此录制段对应多个视频，请从会议列表中重新选择。");
            if (page.Next != null && (visited.Count >= 100 || visited.Contains(page.Next))
                || offset + page.Items.Length > 10000 || !meeting && (page.Next != null || page.Items.Length > 1))
                throw new InvalidDataException("钉钉目录分页异常，请重新打开。");
            var rows = new List<Node>();
            foreach (var video in page.Items)
            {
                var key = Key(link, page, video);
                string id = rootId + "/" + DingLink.Hash(key.Value);
                var number = offset + rows.Count + 1;
                var row = new Node(id, Title(video.Title, meeting ? $"录制 {number}" : "钉钉视频"))
                {
                    Number = meeting ? number.ToString("D2") : null,
                    Note = Reason(video.Right),
                    File = video.Right == SaveRight.NoVideo ? null :
                        new Resource(Id, key.Value, "视频", "mp4", key.Value, meeting ? "段" : "个", "video")
                        { Profile = Profiles[(int)link.Kind] }
                };
                if (!meeting || link.Target == video.Record) target = row;
                rows.Add(row);
            }
            var identity = page.Identity;
            return new(rows, page.Next is not { } next ? null :
                t => Load(next, identity, [.. visited, next], offset + rows.Count, t));
        }

        do { await root.Expand(token); }
        while (root.HasMore && (root.Children.Count == 0 || link.Target != "" && target == null));
        if (root.Children.Count == 0 || link.Target != "" && target == null)
            throw new InvalidDataException("未找到指定录像，请核对链接与当前组织。");
        if (target is { File: null }) throw new InvalidDataException(target.Note ?? "未找到视频。");
        var focus = target?.Id ?? root.Id;
        Scope[] scopes = meeting && target != null
            ? [new("当前录制段", focus), new("本次会议", root.Id)]
            : [new(meeting ? "本次会议" : "当前视频", focus)];
        return new(Id, title, link.Source, null, root, focus, [focus], scopes,
            meeting ? [new(folder, "会议目录")] : []);
    }

    private async Task<(DingVideo Video, string Identity)> Refresh(Output output, CancellationToken ct)
    {
        var key = DingKey.Parse(output.File);
        if (output.Options != Profiles[(int)key.Link.Kind].Defaults)
            throw new InvalidDataException("钉钉录像仅支持 MP4 音视频。");
        var seen = new HashSet<string>();
        string? cursor = null, owner = null;
        do
        {
            var page = await Page(key.Link, cursor, ct);
            owner ??= page.Identity;
            if (page.Identity != owner || DingLink.Hash(page.Scope) != key.Scope) throw Changed();
            var matches = page.Items.Where(x => x.Record == key.Record && x.Media == key.Media).ToArray();
            if (matches.Length > 1) throw Changed();
            if (matches is [var item])
            {
                if (Key(key.Link, page, item).Value != output.File.Key) throw Changed();
                if (item.Right == SaveRight.Unknown)
                    throw new Unconfirmed(Reason(item.Right)!);
                if (Reason(item.Right) is { } problem) throw new InvalidDataException(problem);
                if (!DingTalkTransfer.IsPlaylist(item.Playlist))
                    throw new InvalidDataException("未找到受支持的钉钉 HTTPS 分段点播流。");
                return (item, page.Identity);
            }
            cursor = page.Next;
        } while (cursor != null && seen.Count < 100 && seen.Add(cursor));
        throw Changed();
    }

    private sealed class Unconfirmed(string message) : Exception(message);
    private static InvalidDataException Changed() => new("原录像、组织或文件版本已变化，请重新选择。");

    public async Task<Availability> Inspect(Resource file, Options options, CancellationToken token)
    {
        try
        {
            if (file.TypeId != "video" || file.Extension != "mp4") throw DingLink.Invalid();
            string? identity = null;
            for (int attempt = 0; ; attempt++)
            {
                var (item, owner) = await Refresh(new(file.Reference, "", options), token);
                identity ??= owner;
                if (identity != owner) throw Changed();
                try
                {
                    var plan = await transfer.Plan(item, token);
                    Check(owner, token);
                    var bytes = plan.EstimatedBytes ?? item.Bytes;
                    return new(Bytes: bytes, Extension: "mp4", Estimated: bytes != null, TemporaryBytes: bytes ?? 0);
                }
                catch (DingTalkTransfer.Expired) when (attempt == 0) { }
            }
        }
        catch (Unconfirmed e) { return new(Access.Unknown, e.Message); }
        catch (InvalidDataException e) { return new(Access.Denied, e.Message); }
    }

    public async Task Download(Output output, string work, bool allowRestart, IProgress<Transfer> progress,
        CancellationToken token)
    {
        if (!new MediaContainer("mp4", "mp4").MatchesPath(output.Path))
            throw new InvalidDataException("请重新确认 MP4 保存路径。");
        string? identity = null;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var (item, owner) = await Refresh(output, token);
                identity ??= owner;
                if (owner != identity) throw Changed();
                var plan = await transfer.Plan(item, token);
                Check(owner, token);
                long estimate = plan.EstimatedBytes ?? item.Bytes ?? 0;
                storage.CheckDirectory(work, estimate > long.MaxValue / 2 ? long.MaxValue : estimate * 2);
                var session = await tools.Ensure(progress, token);
                var (files, resumable) = await transfer.Fetch(plan, output.File.Key, owner, work, allowRestart,
                    progress, () => Check(owner, token), token);
                Check(owner, token);
                storage.CheckDirectory(work, estimate);
                progress.Report(new("正在封装钉钉录像", Recovery: resumable ? Recovery.Step : Recovery.Restart));
                await session.Mux(files, false, output.Path, output.Options.Media!, plan.Seconds, token,
                    new(new("mp4", "mp4"), "h264", "aac", plan.Width, plan.Height),
                    new(Video: new(0), Audio: new(files.Length - 1)));
                Check(owner, token);
                return;
            }
            catch (DingTalkTransfer.Expired) when (attempt == 0)
            {
                progress.Report(new("正在刷新钉钉播放地址"));
                allowRestart = false;
            }
        }
    }
}
