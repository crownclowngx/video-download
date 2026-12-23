using System.Net;
using System.Net.Sockets;

namespace VideoDownload.Infrastructure.Network;

/// <summary>仅用于无身份的 HTTPS 媒体请求。每个新连接检查本次 DNS 答案并直接连已核对的 IP。</summary>
public sealed class PublicMediaHandler : DelegatingHandler
{
    // 保守排除 IANA IPv4/IPv6 特殊用途地址，包括其中可路由的服务地址。
    private static readonly IPNetwork[] Excluded = new[] {
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
        "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24", "192.31.196.0/24", "192.52.193.0/24",
        "192.88.99.0/24", "192.168.0.0/16", "192.175.48.0/24", "198.18.0.0/15",
        "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/3",
        "2001::/23", "2001:db8::/32", "2002::/16", "2620:4f:8000::/48", "3fff::/20"
    }.Select(IPNetwork.Parse).ToArray();

    public PublicMediaHandler(Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
        : base(PublicTransport(resolve)) { }

    internal static SocketsHttpHandler PublicTransport(Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null) =>
        new()
        {
            UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(12), MaxResponseHeadersLength = 32,
            ConnectCallback = async (context, ct) =>
            {
                var target = context.DnsEndPoint;
                var ips = await (resolve ?? Dns.GetHostAddressesAsync)(target.Host, ct);
                if (ips.Length == 0 || ips.Any(ip => !Public(ip))) throw Blocked();
                foreach (var ip in ips.OrderBy(ip => ip.AddressFamily != AddressFamily.InterNetwork).Take(4))
                {
                    var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(ip, target.Port), ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (SocketException) { socket.Dispose(); }
                    catch { socket.Dispose(); throw; }
                }
                throw new HttpRequestException("无法连接到媒体服务器。");
            }
        };

    private static bool Public(IPAddress ip) =>
        (ip.AddressFamily == AddressFamily.InterNetwork || ip.AddressFamily == AddressFamily.InterNetworkV6
            && ip.ScopeId == 0 && (ip.GetAddressBytes()[0] & 0xe0) == 0x20)
        && !Excluded.Any(block => block.Contains(ip));

    private static HttpRequestException Blocked() => new("媒体连接不符合出站策略。");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Method != HttpMethod.Get || request.Content != null
            || request.RequestUri is not { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0,
                Fragment.Length: 0, HostNameType: UriHostNameType.Dns, IsLoopback: false } uri
            || !uri.IdnHost.Contains('.') || request.Headers.Any(h => h.Key is not ("User-Agent" or "Range")))
            throw Blocked();
        request.Version = HttpVersion.Version11;
        request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        return base.SendAsync(request, ct);
    }
}
