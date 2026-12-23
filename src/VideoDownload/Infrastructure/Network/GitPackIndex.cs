using System.Runtime.InteropServices;

namespace VideoDownload.Infrastructure.Network;

// LibGit2Sharp 0.32.0 固定依赖 NativeBinaries 2.0.324。用同一个 libgit2 校验并原子发布非 thin pack。
// 目录包有意缺少 blob，不能启用全对象连通性校验。正文不进入该仓库。
internal static class GitPackIndex
{
    private const string Library = "git2-5853918";

    [StructLayout(LayoutKind.Sequential)]
    private struct Progress
    {
        public uint Total, Indexed, Received, Local, Deltas, IndexedDeltas;
        public nuint Bytes;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int git_indexer_new(out nint indexer, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        uint mode, nint odb, nint options);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int git_indexer_append(nint indexer, byte[] data, nuint length, ref Progress progress);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int git_indexer_commit(nint indexer, ref Progress progress);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void git_indexer_free(nint indexer);

    public static void Import(string path, byte[] pack, CancellationToken ct)
    {
        static void Check(int result)
        {
            if (result < 0) throw new InvalidDataException("推荐仓库对象包校验或写入失败。");
        }
        Check(git_indexer_new(out var indexer, path, 0, 0, 0));
        try
        {
            Progress progress = default;
            Check(git_indexer_append(indexer, pack, (nuint)pack.Length, ref progress));
            ct.ThrowIfCancellationRequested();
            Check(git_indexer_commit(indexer, ref progress));
        }
        finally { git_indexer_free(indexer); }
    }
}
