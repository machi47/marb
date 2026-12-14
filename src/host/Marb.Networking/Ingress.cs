using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Marb.Modules.Networking;

namespace Marb.Networking;

// Host adapter owns durable UUID, key storage/ACL, actual listener and firewall rules.
// This is a validated configuration interface, not a second proxy or arbitrary URL fetcher.
public sealed class Ingress : IDisposable
{
    public GatewayIdentity Identity { get; }
    public IPAddress BindAddress { get; }
    public int Port => Identity.Origin.Port;
    public X509Certificate2 Certificate { get; }
    public Uri? LoopbackBackend { get; }

    public Ingress(Guid serverId, string origin, IPAddress bindAddress,
        X509Certificate2 certificate, TimeProvider clock, int? loopbackBackendPort = null)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        if (!IsLocalAddress(bindAddress) && !IPAddress.IsLoopback(bindAddress))
            throw new ArgumentException("Bind an explicit private LAN, tailnet or loopback address.");
        if (!certificate.HasPrivateKey) throw new ArgumentException("Ingress certificate has no private key.");
        Identity = new(serverId, origin, certificate, clock);
        BindAddress = bindAddress;
        Certificate = certificate;
        if (loopbackBackendPort is not null)
        {
            if (loopbackBackendPort is < 1 or > 65535 || loopbackBackendPort == Port)
                throw new ArgumentException("Invalid internal backend port.");
            LoopbackBackend = new Uri($"http://127.0.0.1:{loopbackBackendPort}/");
        }
    }

    public static X509Certificate2 CreateLocalCertificate(string origin, TimeProvider clock)
    {
        var uri = GatewayIdentity.ValidateOrigin(origin);
        using var key = RSA.Create(3072);
        var req = new CertificateRequest("CN=Marb local gateway", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var san = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var ip)) san.AddIpAddress(ip);
        else san.AddDnsName(uri.IdnHost);
        req.CertificateExtensions.Add(san.Build());
        var now = clock.GetUtcNow();
        // Never regenerate silently: host persists the key and fingerprint across restarts.
        return req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
    }

    public static IReadOnlyList<IPAddress> LocalCandidates() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address).Where(IsLocalAddress).Distinct()
            .OrderBy(a => a.ToString(), StringComparer.Ordinal).ToArray();

    public static bool IsLocalAddress(IPAddress address)
    {
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) ||
                (b[0] == 192 && b[1] == 168) || (b[0] == 100 && b[1] is >= 64 and <= 127);
        return address.AddressFamily == AddressFamily.InterNetworkV6 && (b[0] & 0xfe) == 0xfc;
    }
    public void Dispose() => Certificate.Dispose();
}
