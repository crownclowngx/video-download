namespace VideoDownload.Providers;

internal static class FixedFileValidation
{
    internal static async Task Pdf(string path, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        var tail = new byte[Math.Min(1024, file.Length)];
        file.Seek(-tail.Length, SeekOrigin.End);
        await file.ReadExactlyAsync(tail, token);
        if (tail.AsSpan().IndexOf("%%EOF"u8) < 0)
            throw new InvalidDataException("PDF 缺少结束标记。");
    }
}
