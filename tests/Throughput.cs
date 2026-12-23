#:project ../src/VideoDownload/VideoDownload.csproj
#:property PublishAot=false
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using VideoDownload.Core;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Providers.Bilibili;

// 回环源按每条请求独立限速。用真实 HTTP 核对传输耗时、重传与内容。
const int size = 256 << 20;
var data = new byte[1 << 20];
new Random(37).NextBytes(data);
using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
for (int i = 0; i < size / data.Length; i++)
    hash.AppendData(data);
var expected = hash.GetHashAndReset();
using var server = new TcpListener(IPAddress.Loopback, 0);
server.Start();
var uri = new Uri($"http://{server.LocalEndpoint}/media");
var folder = Directory.CreateTempSubdirectory("shiliu-speed-");
using var api = new BiliApi();
var transfer = new BiliTransfer(api, new Bandwidth(), new OutputStorage());
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
int requests = 0;
var accept = Task.Run(async () =>
{
    while (!timeout.IsCancellationRequested)
    {
        var client = await server.AcceptTcpClientAsync(timeout.Token);
        _ = Serve(client);
    }
});
try
{
    foreach (var mode in new[] { "limited", "fast" })
    {
        for (int run = 0; run < 4; run++)
        {
            var path = Path.Combine(folder.FullName, mode + run);
            var before = requests;
            var clock = Stopwatch.StartNew();
            await transfer.Fetch([new Uri(uri, mode)], path, mode, size, false, (_, _, _, _) => { }, timeout.Token);
            clock.Stop();
            await using (var input = File.OpenRead(path))
                if (!(await SHA256.HashDataAsync(input)).SequenceEqual(expected))
                    throw new InvalidDataException("摘要不一致");
            Console.WriteLine($"{mode} {run}: {clock.Elapsed.TotalSeconds:F3}s requests={requests - before} SHA256 OK");
            File.Delete(path);
        }
    }
}
finally
{
    timeout.Cancel();
    try { await accept; } catch (OperationCanceledException) { }
    folder.Delete(true);
}

async Task Serve(TcpClient client)
{
    using (client)
    try
    {
        Interlocked.Increment(ref requests);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var limited = (await reader.ReadLineAsync())!.Contains("/limited");
        int start = 0, end = size - 1;
        while (await reader.ReadLineAsync() is { Length: > 0 } line)
        {
            if (!line.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase))
                continue;
            var range = line[13..].Split('-');
            start = int.Parse(range[0]);
            if (range[1].Length > 0)
                end = int.Parse(range[1]);
        }
        var header = $"HTTP/1.1 206 Partial Content\r\nContent-Range: bytes {start}-{end}/{size}\r\n"
            + $"Content-Length: {end - start + 1}\r\nETag: \"v1\"\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
        var clock = Stopwatch.StartNew();
        for (var pos = start; pos <= end;)
        {
            int count = Math.Min(end + 1 - pos, data.Length - pos % data.Length);
            if (limited)
            {
                var delay = TimeSpan.FromSeconds((pos + count - start) / (16d * data.Length)) - clock.Elapsed;
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay);
            }
            await stream.WriteAsync(data.AsMemory(pos % data.Length, count));
            pos += count;
        }
    }
    catch (IOException) { } // 探测后客户端可关闭首个响应。
}
