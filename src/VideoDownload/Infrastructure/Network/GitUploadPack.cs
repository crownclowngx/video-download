using System.Globalization;
using System.Text;
using VideoDownload.Manifests;

namespace VideoDownload.Infrastructure.Network;

// 仅访问推荐仓库。LibGit2Sharp 的 FetchOptions 未提供 blob:none，通过共享 HTTP 预算发起 Git v2 请求。
internal sealed class GitUploadPack(SubscriptionSources http)
{
    private const string Endpoint = GiteeDirectory.Root + ".git/git-upload-pack";

    private async Task<byte[]> Send(string command, IEnumerable<string> args, int limit, CancellationToken ct)
    {
        static string Line(string s) => $"{s.Length + 5:x4}{s}\n";
        var body = Line("command=" + command) + "0001" + string.Concat(args.Select(Line)) + "0000";
        var result = await http.Request(Endpoint, ct, limit, gitHost: "gitee.com",
            uploadPack: Encoding.ASCII.GetBytes(body)).ConfigureAwait(false);
        return result.Data!;
    }

    private static InvalidDataException Invalid() => new("推荐仓库返回的 Git 数据不完整。");

    private static IEnumerable<ReadOnlyMemory<byte>> Packets(byte[] data)
    {
        int pos = 0;
        while (pos + 4 <= data.Length)
        {
            if (!int.TryParse(Encoding.ASCII.GetString(data, pos, 4), NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out var n)) throw Invalid();
            pos += 4;
            if (n == 0 && pos == data.Length) yield break;
            if (n == 1) continue;
            if (n <= 4 || n > 65520 || pos + n - 4 > data.Length) throw Invalid();
            yield return data.AsMemory(pos, n - 4);
            pos += n - 4;
        }
        throw Invalid();
    }

    public async Task<string> Master(CancellationToken ct)
    {
        var data = await Send("ls-refs", ["ref-prefix refs/heads/master"], 65536, ct).ConfigureAwait(false);
        string? head = null;
        foreach (var packet in Packets(data))
        {
            var fields = Encoding.ASCII.GetString(packet.Span).TrimEnd('\n').Split(' ');
            if (fields.Length >= 2 && fields[1] == "refs/heads/master") head = GitCourses.ObjectId(fields[0]);
        }
        return head ?? throw Invalid();
    }

    public async Task<byte[]> Fetch(string id, bool directory, string? have, CancellationToken ct)
    {
        List<string> args = ["no-progress", "ofs-delta"];
        if (directory) args.Add("filter blob:none");
        args.Add("want " + GitCourses.ObjectId(id));
        if (have != null) args.Add("have " + GitCourses.ObjectId(have));
        args.Add("done");
        var data = await Send("fetch", args, ManifestFormat.MaxBytes + 65536, ct).ConfigureAwait(false);
        using var pack = new MemoryStream();
        bool started = false;
        foreach (var part in Packets(data))
        {
            ct.ThrowIfCancellationRequested();
            if (!started)
            {
                if (!part.Span.SequenceEqual("packfile\n"u8)) throw Invalid();
                started = true;
                continue;
            }
            if (part.Span[0] == 2) continue;
            if (part.Span[0] != 1) throw Invalid();
            pack.Write(part.Span[1..]);
        }
        var bytes = pack.ToArray();
        if (bytes.Length < 32 || !bytes.AsSpan(0, 4).SequenceEqual("PACK"u8)) throw Invalid();
        return bytes;
    }
}
