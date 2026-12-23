namespace VideoDownload.Core;

/// <summary>
/// 应用私有数据根目录。生产环境按当前用户隔离，回归测试可传入独立的临时目录。
/// </summary>
public sealed class LocalData(string root)
{
    public static LocalData Default() =>
        new(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Shiliu"
            )
        );

    public string Location(string name)
    {
        Directory.CreateDirectory(root);
        return Path.Combine(root, name);
    }

    /// <summary>
    /// 先将完整数据写到同级临时文件并刷盘，再替换旧版本，降低中断导致半份 JSON 的风险。
    /// 调用方应串行写入同一路径。任务状态在 UI 线程写入，断点文件由对应文件任务独占。
    /// </summary>
    public static void Atomic(string path, byte[] data)
    {
        var temp = path + ".new";
        using (var stream = File.Create(temp))
        {
            stream.Write(data);
            stream.Flush(true);
        }
        File.Move(temp, path, true);
    }

    internal static FailureKind Classify(Exception error) => error switch
    {
        HttpRequestException or OperationCanceledException or TimeoutException => FailureKind.Network,
        IOException io when DiskFull(io) => FailureKind.DiskFull,
        UnauthorizedAccessException => FailureKind.AccessDenied,
        InvalidDataException or JsonException => FailureKind.InvalidData,
        _ => FailureKind.Unknown,
    };

    private static bool DiskFull(IOException io) => OperatingSystem.IsWindows()
        ? (io.HResult & 0xffff) is 39 or 112
        : (io.HResult & 0xffff) == 28;

    /// <summary>仅用于当前界面，异常说明不得直接写入工作区。</summary>
    public static string Reason(Exception e) =>
        e switch
        {
            HttpRequestException h => h.StatusCode == null
                ? "网络连接失败，请检查网络并重试。"
                : $"网络请求失败（{(int)h.StatusCode}）。",
            OperationCanceledException => "操作已取消或超时。",
            JsonException => "数据格式异常，请重试。",
            IOException io when DiskFull(io) =>
                "磁盘空间不足。请释放空间后重试，已验证的文件和片段可以保留。",
            UnauthorizedAccessException => "无法访问保存位置，请更换目录。",
            _ => e.Message,
        };
}
