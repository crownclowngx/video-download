using System.ComponentModel;

namespace VideoDownload.Infrastructure.Extraction;

public interface IExtractionChannel
{
    Task<byte[]> Exchange(byte[] request, CancellationToken ct);
}

/// <summary>每次启动独立进程。启动参数仅来自工具配置，用户输入仅经 stdin 传递。</summary>
public sealed class ProcessChannel(Func<CancellationToken, Task<ProcessStartInfo>> prepare, TimeSpan timeout, int parallel = 2)
    : IExtractionChannel, IDisposable
{
    private readonly SemaphoreSlim slots = new(Math.Clamp(parallel, 1, 6));

    public async Task<byte[]> Exchange(byte[] request, CancellationToken ct)
    {
        await slots.WaitAsync(ct);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            var start = await prepare(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
            using var child = Process.Start(start) ?? throw new ExtractionException(ExtractionError.Failed);
            void Stop()
            {
                try { child.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
            }

            using var cancel = deadline.Token.Register(Stop);
            var output = Read(child.StandardOutput.BaseStream, 2 * 1024 * 1024, true);
            var errors = Read(child.StandardError.BaseStream, 128 * 1024, false);
            try
            {
                await Task.WhenAll(Send(), output, errors, child.WaitForExitAsync(deadline.Token));
                deadline.Token.ThrowIfCancellationRequested();
                if (child.ExitCode != 0)
                    throw new ExtractionException(ExtractionError.Failed);
                return await output;
            }
            catch (IOException)
            {
                deadline.Token.ThrowIfCancellationRequested();
                throw new ExtractionException(ExtractionError.Failed);
            }
            finally
            {
                if (!child.HasExited)
                    Stop();
            }

            async Task Send()
            {
                using var input = child.StandardInput.BaseStream;
                await input.WriteAsync(request, deadline.Token);
            }

            async Task<byte[]> Read(Stream stream, int limit, bool capture)
            {
                using var result = new MemoryStream();
                var buffer = new byte[16384];
                int n;
                while ((n = await stream.ReadAsync(buffer, deadline.Token)) != 0)
                {
                    limit -= n;
                    if (limit < 0)
                    {
                        Stop();
                        throw new ExtractionException(ExtractionError.Limit);
                    }
                    if (capture)
                        result.Write(buffer, 0, n);
                }
                return result.ToArray();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ExtractionException(ExtractionError.Timeout);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            ct.ThrowIfCancellationRequested();
            throw new ExtractionException(ExtractionError.Missing);
        }
        finally { slots.Release(); }
    }

    public void Dispose() => slots.Dispose();
}
