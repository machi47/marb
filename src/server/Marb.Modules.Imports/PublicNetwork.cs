using System.Net;
using System.Net.Sockets;
using Marb.Contracts;

namespace Marb.Modules.Imports;

/// Only public HTTP(S) destinations. DNS is resolved at connect time, and the checked
/// address itself is connected to; never delegate a second lookup to HttpClient.
public static class PublicNetwork
{
    public static Uri Parse(string? value, bool allowHttp = false)
    {
        if (value is null || value.Length > 4096 || value.Any(char.IsControl) ||
            value.Contains('\\') || !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == "https" || (allowHttp && uri.Scheme == "http")) ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            throw Blocked();
        var host = uri.IdnHost.Trim('[', ']', '.').ToLowerInvariant();
        if (host.Length == 0 || host.Contains('%') || host == "localhost" ||
            host.EndsWith(".localhost") || host.EndsWith(".local") || host.EndsWith(".internal") ||
            host.EndsWith(".home.arpa") || host.EndsWith(".onion") ||
            (IPAddress.TryParse(host, out var ip) ? !IsPublic(ip) : !host.Contains('.')))
            throw Blocked();
        return uri;
    }

    public static Uri Redirect(Uri source, Uri? location, bool allowHttp)
    {
        if (location is null || !Uri.TryCreate(source, location, out var target))
            throw Blocked();
        target = Parse(target.AbsoluteUri, allowHttp);
        if (source.Scheme == "https" && target.Scheme != "https") throw Blocked();
        return target;
    }

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            int a = b[0], c = b[1], d = b[2];
            return !(a is 0 or 10 or 127 || a >= 224 ||
                (a == 100 && c >= 64 && c <= 127) ||
                (a == 169 && c == 254) ||
                (a == 172 && c >= 16 && c <= 31) ||
                (a == 192 && (c == 168 || (c == 0 && (d == 0 || d == 2)) ||
                    (c == 88 && d == 99))) ||
                (a == 198 && (c is 18 or 19 || (c == 51 && d == 100))) ||
                (a == 203 && c == 0 && d == 113));
        }
        if (address.AddressFamily != AddressFamily.InterNetworkV6 || address.ScopeId != 0)
            return false;
        // Conservative global unicast only; exclude IETF protocol space, documentation,
        // 6to4 and the newer documentation prefix. No NAT64/mapped/link-local routes.
        return (b[0] & 0xe0) == 0x20 &&
            !(b[0] == 0x20 && b[1] == 0x01 && (b[2] < 2 || (b[2] == 0x0d && b[3] == 0xb8))) &&
            !(b[0] == 0x20 && b[1] == 0x02) &&
            !(b[0] == 0x3f && b[1] == 0xff);
    }

    public static IReadOnlyList<IPAddress> CheckAnswers(IEnumerable<IPAddress> answers)
    {
        var addresses = answers.Distinct().ToArray();
        if (addresses.Length is < 1 or > 32 || addresses.Any(a => !IsPublic(a)))
            throw Blocked();
        return addresses;
    }

    public static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.Zero, MaxConnectionsPerServer = 2,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            MaxResponseHeadersLength = 32,
            ConnectCallback = ConnectAsync
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact };
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host.Trim('[', ']');
        var addresses = CheckAnswers(IPAddress.TryParse(host, out var ip)
            ? [ip] : await Dns.GetHostAddressesAsync(host, ct));
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException("Public origin connection failed.");
    }

    private static MarbException Blocked() =>
        new(400, "import_url_blocked", "The URL or redirect is not an allowed public origin.");
}
