using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Marb.Modules.Networking;

public sealed class GatewayIdentity
{
    public Guid ServerId { get; }
    public Uri Origin { get; }
    public string Fingerprint { get; }
    public DateTimeOffset ValidUntil { get; }

    // Certificate must be the leaf actually presented by the selected ingress.
    // Do not load an arbitrary certificate supplied by a client.
    public GatewayIdentity(Guid serverId, string origin, X509Certificate2 certificate, TimeProvider clock)
    {
        if (serverId == Guid.Empty) throw new ArgumentException("Missing stable server ID.");
        ServerId = serverId;
        Origin = ValidateOrigin(origin);
        var now = clock.GetUtcNow().UtcDateTime;
        if (certificate.NotBefore.ToUniversalTime() > now || certificate.NotAfter.ToUniversalTime() <= now)
            throw new ArgumentException("Ingress certificate is not currently valid.");
        ValidUntil = new DateTimeOffset(certificate.NotAfter.ToUniversalTime());
        Fingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();
    }

    public static Uri ValidateOrigin(string origin)
    {
        if (string.IsNullOrWhiteSpace(origin) || origin.Length > 512 ||
            origin.Any(char.IsControl) || origin.Contains('\\') ||
            !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.Port is < 1 or > 65535 || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath != "/" ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            throw new ArgumentException("An explicit HTTPS origin is required.");
        if (IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var ip) &&
            (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.IsIPv6Multicast ||
             ip.IsIPv6LinkLocal || ip.IsIPv4MappedToIPv6 || ip.GetAddressBytes()[0] is >= 224 and <= 239 && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
            throw new ArgumentException("Non-routable or ambiguous origin.");
        if (uri.IdnHost.Contains('%')) throw new ArgumentException("Scoped addresses are not supported.");
        return new Uri(uri.GetLeftPart(UriPartial.Authority));
    }
}
