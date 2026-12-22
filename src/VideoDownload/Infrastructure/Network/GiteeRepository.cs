using System.IO.Compression;
using System.Security.Cryptography;
using LibGit2Sharp;
using VideoDownload.Manifests;

namespace VideoDownload.Infrastructure.Network;

/// <summary>目录和已安装的推荐共用一个只存提交与树的裸仓库。没有工作区、凭据、外部 Git 或脚本。</summary>
public sealed class GiteeRepository(SubscriptionSources http, LocalData local)
{
    private readonly GitUploadPack remote = new(http);
    private readonly SemaphoreSlim gate = new(1, 1);
    private const string Ref = "refs/remotes/origin/master";
    private string? recent;
    private long checkedAt;

    // 订阅批量检查共用短时间内同一次分支查询，频道的显式刷新始终重新查询。
    internal Task<T> Read<T>(string? revision, bool refresh, Func<Repository, Commit, T> read,
        CancellationToken ct) => Task.Run(async () =>
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var root = local.Location("recommended.git");
            if (!Repository.IsValid(root)) Repository.Init(root, isBare: true);
            var useRecent = !refresh && recent != null && Environment.TickCount64 - checkedAt < 30000;
            var head = revision ?? (useRecent ? recent! : await remote.Master(ct).ConfigureAwait(false));
            var id = new ObjectId(GitCourses.ObjectId(head));
            string? have;
            using (var repo = new Repository(root))
            {
                have = repo.Lookup<Commit>(id) != null ? head : repo.Branches["origin/master"]?.Tip?.Sha;
            }
            if (have != head)
            {
                var pack = await remote.Fetch(head, true, have, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                GitPackIndex.Import(Path.Combine(root, "objects", "pack"), pack, ct);
            }
            using var snapshot = new Repository(root);
            var commit = snapshot.Lookup<Commit>(id) ?? throw new InvalidDataException("推荐仓库缺少指定提交。");
            var result = read(snapshot, commit);
            ct.ThrowIfCancellationRequested();
            if (revision == null && !useRecent)
            {
                if (snapshot.Refs[Ref]?.TargetIdentifier != head) snapshot.Refs.Add(Ref, id, true);
                recent = head;
                checkedAt = Environment.TickCount64;
            }
            return result;
        }
        catch (LibGit2SharpException ex) { throw new InvalidDataException("无法读取推荐仓库。", ex); }
        finally { gate.Release(); }
    }, ct);

    internal static string? BlobId(Commit commit, string path) =>
        commit.Tree[path] is { Mode: Mode.NonExecutableFile or Mode.ExecutableFile } e ? e.Target.Sha : null;

    internal static IEnumerable<(string Path, string Blob)> Files(Tree tree, CancellationToken ct, int depth = 0)
    {
        if (depth > 64) throw new InvalidDataException("仓库目录过深。");
        foreach (var e in tree)
        {
            ct.ThrowIfCancellationRequested();
            if (e.Name.Contains('\\') || e.Name.Any(char.IsControl) || e.Name is "." or ".." ||
                string.IsNullOrWhiteSpace(e.Name)) continue;
            if (e.Mode == Mode.Directory)
            {
                foreach (var file in Files((Tree)e.Target, ct, depth + 1)) yield return file;
            }
            else if (e.Mode is Mode.NonExecutableFile or Mode.ExecutableFile &&
                e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                yield return (e.Path.Replace('\\', '/'), e.Target.Sha);
        }
    }

    // 独立请求一个 blob，不声明 have，响应只能是单个非增量对象。先限制解压长度，再核对 Git 对象 ID。
    internal async Task<byte[]> Blob(string id, CancellationToken ct)
    {
        var pack = await remote.Fetch(id, false, null, ct).ConfigureAwait(false);
        if (!pack.AsSpan(4, 8).SequenceEqual(new byte[] { 0, 0, 0, 2, 0, 0, 0, 1 }) ||
            !SHA1.HashData(pack.AsSpan(0, pack.Length - 20)).AsSpan().SequenceEqual(pack.AsSpan(pack.Length - 20)) ||
            (pack[12] & 0x70) != 0x30)
            throw new InvalidDataException("清单对象包不匹配。");
        int pos = 13, size = pack[12] & 15;
        for (int shift = 4; (pack[pos - 1] & 128) != 0; shift += 7)
        {
            if (shift > 18 || pos >= pack.Length - 20) throw new InvalidDataException("清单长度无效。");
            size |= (pack[pos++] & 127) << shift;
        }
        ManifestFormat.CheckSize(size);
        var data = new byte[size];
        using var buffer = new MemoryStream(pack, pos, pack.Length - 20 - pos);
        using var stream = new ZLibStream(buffer, CompressionMode.Decompress);
        await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        if (stream.ReadByte() != -1) throw new InvalidDataException("清单长度不符。");
        GitCourses.VerifyBlob(data, id);
        return data;
    }
}
