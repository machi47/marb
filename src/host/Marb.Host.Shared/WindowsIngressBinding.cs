using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;

namespace Marb.Host.Shared;

/// Host-owned TLS descriptor, not a second gateway or identity authority.
/// Lane 09's ConfigurePrivateMarbIngress consumes the same actual leaf.
public sealed record WindowsIngressBinding(int SchemaVersion, string Origin,
    string[] BindAddresses, string Fingerprint, string GatewaySid, Guid? ExpectedServerId)
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Marb", "ingress", "binding.json");

    public static WindowsIngressBinding Read(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path)
            throw new InvalidDataException("Canonical ingress descriptor path required.");
        var info = new FileInfo(path);
        if (!info.Exists || info.Length is <= 0 or > 65536 ||
            info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Ingress descriptor is missing or unsafe.");
        for (var directory = info.Directory; directory is not null; directory = directory.Parent)
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Linked ingress directory.");
        var binding = JsonSerializer.Deserialize<WindowsIngressBinding>(File.ReadAllBytes(path), HostWire.Json)
            ?? throw new InvalidDataException("Missing ingress binding.");
        binding.Validate();
        return binding;
    }

    public Uri Validate()
    {
        if (SchemaVersion != 1 || ExpectedServerId == Guid.Empty ||
            string.IsNullOrWhiteSpace(Origin) || Origin.Length > 512 ||
            Origin.Any(char.IsControl) || Origin.Contains('\\') ||
            !Uri.TryCreate(Origin, UriKind.Absolute, out var origin) ||
            origin.Scheme != Uri.UriSchemeHttps || origin.Port is < 1 or > 65535 ||
            origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0 ||
            origin.AbsolutePath != "/" || origin.IdnHost.Contains('%') ||
            origin.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            throw new InvalidDataException("Explicit private HTTPS origin required.");
        if (Fingerprint is null || Fingerprint.Length != 64 ||
            !Fingerprint.All(Uri.IsHexDigit) || GatewaySid is null ||
            !System.Text.RegularExpressions.Regex.IsMatch(GatewaySid, @"^S-1-5-80-(\d+-){4}\d+$"))
            throw new InvalidDataException("Invalid certificate fingerprint or service SID.");
        var addresses = Addresses();
        if (IPAddress.TryParse(origin.IdnHost.Trim('[', ']'), out var numeric) && !addresses.Contains(numeric))
            throw new InvalidDataException("Numeric origin must match an explicit bind address.");
        return new Uri(origin.GetLeftPart(UriPartial.Authority));
    }

    public IReadOnlyList<IPAddress> Addresses(bool requireAssigned = false)
    {
        if (BindAddresses is null || BindAddresses.Length is < 1 or > 16)
            throw new InvalidDataException("Explicit private bind addresses required.");
        var addresses = new List<IPAddress>();
        foreach (var value in BindAddresses)
        {
            if (value is null || value.Contains('%') || !IPAddress.TryParse(value, out var address) ||
                !IsPrivate(address) || addresses.Contains(address))
                throw new InvalidDataException("Public, wildcard, scoped, or duplicate bind address.");
            addresses.Add(address);
        }
        if (requireAssigned)
        {
            var assigned = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address).ToHashSet();
            if (addresses.Any(a => !IPAddress.IsLoopback(a) && !assigned.Contains(a)))
                throw new InvalidDataException("A configured address is no longer assigned; explicit reconfiguration required.");
        }
        return addresses.AsReadOnly();
    }

    public static bool IsPrivate(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6 || address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.IPv6Any)) return false;
        if (IPAddress.IsLoopback(address)) return true;
        var b = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork
            ? b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 ||
              b[0] == 192 && b[1] == 168 || b[0] == 100 && b[1] is >= 64 and <= 127
            : address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0 && (b[0] & 0xfe) == 0xfc;
    }

    public override string ToString() => "WindowsIngressBinding [redacted]";
}

public static class IngressLeafValidation
{
    public static string Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();

    public static bool MatchesPinnedLeaf(X509Certificate2 certificate, string fingerprint,
        string hostname, TimeProvider clock)
    {
        if (fingerprint is null || fingerprint.Length != 64 || !fingerprint.All(Uri.IsHexDigit)) return false;
        try
        {
            var now = clock.GetUtcNow().UtcDateTime;
            if (certificate.NotBefore.ToUniversalTime() > now || certificate.NotAfter.ToUniversalTime() <= now ||
                !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(fingerprint), SHA256.HashData(certificate.RawData)) ||
                !certificate.MatchesHostname(hostname.Trim('[', ']'), allowWildcards: false, allowCommonName: false))
                return false;
            var usage = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().ToArray();
            return usage.Length == 1 && usage[0].EnhancedKeyUsages.Cast<Oid>()
                .Any(o => o.Value == "1.3.6.1.5.5.7.3.1") &&
                !certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(x => x.CertificateAuthority);
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException or InvalidOperationException)
        { return false; }
    }

    public static void ValidateLeaf(WindowsIngressBinding binding, X509Certificate2 certificate, TimeProvider clock)
    {
        var origin = binding.Validate();
        if (!certificate.HasPrivateKey ||
            !MatchesPinnedLeaf(certificate, binding.Fingerprint, origin.IdnHost, clock) ||
            binding.Addresses().Any(a => !MatchesPinnedLeaf(certificate, binding.Fingerprint, a.ToString(), clock)))
            throw new CryptographicException("Ingress leaf is invalid, changed or missing a required SAN.");
        using var rsa = certificate.GetRSAPrivateKey();
        if (rsa is null || rsa.KeySize < 2048)
            throw new CryptographicException("Approved RSA key required.");
    }
}

[SupportedOSPlatform("windows")]
public static class WindowsIngressCertificateStore
{
    /// Normal service startup: no PFX export/import, trust-store changes or implicit key generation.
    public static X509Certificate2 LoadForService(WindowsIngressBinding binding, TimeProvider clock)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!string.Equals(identity.User?.Value, binding.GatewaySid, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Gateway must run under its configured dedicated virtual service account.");
        return LoadAndCheck(binding, clock);
    }

    /// Local provisioning verifier; does not prove the service account can use the key.
    public static X509Certificate2 CheckProvisioned(WindowsIngressBinding binding, TimeProvider clock) =>
        LoadAndCheck(binding, clock);

    private static X509Certificate2 LoadAndCheck(WindowsIngressBinding binding, TimeProvider clock)
    {
        binding.Validate();
        _ = binding.Addresses(requireAssigned: true);
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        X509Certificate2? selected = null;
        var all = store.Certificates;
        try
        {
            foreach (var certificate in all)
            {
                if (!string.Equals(IngressLeafValidation.Fingerprint(certificate), binding.Fingerprint, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (selected is not null) throw new CryptographicException("Ambiguous ingress leaf.");
                selected = certificate;
            }
            if (selected is null) throw new CryptographicException("Configured ingress leaf is missing.");
            IngressLeafValidation.ValidateLeaf(binding, selected, clock);
            using var rsa = selected.GetRSAPrivateKey();
            if (rsa is not RSACng cng)
                throw new CryptographicException("Persisted Windows CNG machine key required.");
            if (!cng.Key.IsMachineKey || cng.Key.IsEphemeral || cng.Key.ExportPolicy != CngExportPolicies.None)
                throw new CryptographicException("Ingress key must be machine-persisted and non-exportable.");
            var challenge = RandomNumberGenerator.GetBytes(32);
            var signature = rsa.SignData(challenge, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var publicKey = selected.GetRSAPublicKey();
            if (publicKey is null || !publicKey.VerifyData(challenge, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                throw new CryptographicException("Ingress key access verification failed.");
            foreach (var cert in all) if (!ReferenceEquals(cert, selected)) cert.Dispose();
            return selected;
        }
        catch
        {
            foreach (var cert in all) cert.Dispose();
            throw;
        }
    }
}
