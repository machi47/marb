using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Marb.Host.Shared;

/// Host-owned immutable descriptor. No plaintext DB secret, private key, module
/// routing, or alternative identity authority is embedded in this record.
public sealed record WindowsGatewayRuntimeSpec(int SchemaVersion, Guid ExpectedServerId,
    string GatewaySid, string KeyEncryptionPfxSha256, bool KeyEscrowAcknowledged);

public sealed class WindowsGatewayDeployment
{
    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.CommonApplicationData), "Marb", "gateway", "runtime.json");
    public WindowsGatewayRuntimeSpec Spec { get; }
    private string Root { get; }
    public string RuntimeConnectionFile => Path.Combine(Root, "secrets", "runtime-connection.txt");
    public string KeyEncryptionCertificatePath => Path.Combine(Root, "secrets", "key-encryption.pfx");
    public string KeyEncryptionPasswordFile => Path.Combine(Root, "secrets", "key-encryption-password.txt");
    public string ProviderKeyRingPath => Path.Combine(Root, "provider-keys");
    public string LocatorKeyRingPath => Path.Combine(Root, "locator-keys");

    private WindowsGatewayDeployment(string root, WindowsGatewayRuntimeSpec spec) { Root = root; Spec = spec; }

    public static WindowsGatewayDeployment Read(string path)
    {
        var bytes = ReadBounded(path, 65536);
        var spec = JsonSerializer.Deserialize<WindowsGatewayRuntimeSpec>(bytes, HostWire.Json)
            ?? throw new InvalidDataException("Missing gateway runtime descriptor.");
        if (spec.SchemaVersion != 1 || spec.ExpectedServerId == Guid.Empty || !spec.KeyEscrowAcknowledged ||
            spec.GatewaySid is null || !Regex.IsMatch(spec.GatewaySid, @"^S-1-5-80-(\d+-){4}\d+$") ||
            spec.KeyEncryptionPfxSha256 is null || spec.KeyEncryptionPfxSha256.Length != 64 ||
            !spec.KeyEncryptionPfxSha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid gateway runtime identity or key escrow acknowledgement.");
        var deployment = new WindowsGatewayDeployment(Path.GetDirectoryName(path)!, spec);
        CheckPath(deployment.ProviderKeyRingPath, directory: true);
        CheckPath(deployment.LocatorKeyRingPath, directory: true);
        _ = ReadSecret(deployment.RuntimeConnectionFile, 16384);
        _ = ReadSecret(deployment.KeyEncryptionPasswordFile, 4096);
        CheckPath(deployment.KeyEncryptionCertificatePath, directory: false);
        return deployment;
    }

    [SupportedOSPlatform("windows")]
    public static WindowsGatewayDeployment ReadForService()
    {
        var deployment = Read(DefaultPath);
        using var identity = WindowsIdentity.GetCurrent();
        if (!string.Equals(identity.User?.Value, deployment.Spec.GatewaySid, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Gateway runtime descriptor requires the configured virtual service account.");
        return deployment;
    }

    /// Encrypted, separately escrowed RSA PFX for data-protection keys; not the
    /// non-exportable machine TLS key. The caller owns the returned certificate.
    public X509Certificate2 LoadKeyEncryptionCertificate(WindowsIngressBinding ingress,
        X509Certificate2 ingressLeaf, TimeProvider clock)
    {
        if (ingress.ExpectedServerId != Spec.ExpectedServerId ||
            !string.Equals(ingress.GatewaySid, Spec.GatewaySid, StringComparison.Ordinal) ||
            !string.Equals(IngressLeafValidation.Fingerprint(ingressLeaf), ingress.Fingerprint, StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException("Gateway and approved ingress identity differ.");
        IngressLeafValidation.ValidateLeaf(ingress, ingressLeaf, clock);
        var bytes = ReadBounded(KeyEncryptionCertificatePath, 1024 * 1024);
        X509Certificate2? certificate = null;
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(Spec.KeyEncryptionPfxSha256), SHA256.HashData(bytes)))
                throw new CryptographicException("Gateway encryption PFX changed.");
            var password = ReadSecret(KeyEncryptionPasswordFile, 4096);
            certificate = X509CertificateLoader.LoadPkcs12(bytes, password, X509KeyStorageFlags.EphemeralKeySet);
            var now = clock.GetUtcNow().UtcDateTime;
            if (!certificate.HasPrivateKey || certificate.NotBefore.ToUniversalTime() > now ||
                certificate.NotAfter.ToUniversalTime() <= now ||
                certificate.GetPublicKey().AsSpan().SequenceEqual(ingressLeaf.GetPublicKey()))
                throw new CryptographicException("A current distinct key-encryption certificate is required.");
            using var privateKey = certificate.GetRSAPrivateKey();
            using var publicKey = certificate.GetRSAPublicKey();
            if (privateKey is null || publicKey is null || privateKey.KeySize < 2048)
                throw new CryptographicException("RSA key-encryption certificate required.");
            var usage = certificate.Extensions.OfType<X509KeyUsageExtension>().ToArray();
            if (usage.Length > 0 && !usage.Any(x => x.KeyUsages.HasFlag(X509KeyUsageFlags.KeyEncipherment)))
                throw new CryptographicException("Key-encipherment usage required.");
            var challenge = RandomNumberGenerator.GetBytes(32);
            var decoded = privateKey.Decrypt(publicKey.Encrypt(challenge, RSAEncryptionPadding.OaepSHA256), RSAEncryptionPadding.OaepSHA256);
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(challenge, decoded))
                    throw new CryptographicException("Gateway key-encryption proof failed.");
            }
            finally { CryptographicOperations.ZeroMemory(challenge); CryptographicOperations.ZeroMemory(decoded); }
            var result = certificate; certificate = null;
            return result;
        }
        finally { certificate?.Dispose(); CryptographicOperations.ZeroMemory(bytes); }
    }

    /// Exact core settings. Owner must bind these in its actual SCM composition,
    /// reject conflicting external overrides, and consume the machine ingress.
    public IReadOnlyDictionary<string, string?> ConfigurationValues() => new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
    {
        ["Marb:Database:RuntimeOnly"] = "true",
        ["Marb:Database:ExpectedServerId"] = Spec.ExpectedServerId.ToString("D"),
        ["Marb:Database:RuntimeConnectionFile"] = RuntimeConnectionFile,
        ["Marb:Security:ProviderKeyRingPath"] = ProviderKeyRingPath,
        ["Marb:Security:LocatorKeyRingPath"] = LocatorKeyRingPath,
        ["Marb:Security:KeyEncryptionCertificatePath"] = KeyEncryptionCertificatePath,
        ["Marb:Security:KeyEncryptionPasswordFile"] = KeyEncryptionPasswordFile,
        ["Marb:Ingress:WindowsBindingPath"] = WindowsIngressBinding.DefaultPath,
        ["Marb:Ingress:ExpectedServerId"] = Spec.ExpectedServerId.ToString("D"),
        ["Marb:Host:WindowsPipeEnabled"] = "true",
        ["Marb:Modules:host"] = "true",
        ["Marb:Modules:networking"] = "true"
    };

    private static void CheckPath(string path, bool directory)
    {
        if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetFullPath(path), path,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Canonical gateway path required.");
        FileSystemInfo info = directory ? new DirectoryInfo(path) : new FileInfo(path);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Missing or linked gateway path.");
        for (var part = directory ? ((DirectoryInfo)info).Parent : ((FileInfo)info).Directory;
            part is not null; part = part.Parent)
            if (part.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Linked gateway ancestor.");
    }

    private static byte[] ReadBounded(string path, int maximum)
    {
        CheckPath(path, directory: false);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length <= 0 || file.Length > maximum) throw new InvalidDataException("Invalid gateway file size.");
        byte[] bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw new IOException("Gateway file changed while reading.");
        return bytes;
    }

    private static string ReadSecret(string path, int maximum)
    {
        var bytes = ReadBounded(path, maximum);
        try
        {
            var secret = new UTF8Encoding(false, true).GetString(bytes).TrimEnd('\r', '\n');
            if (secret.Length == 0 || secret.Any(char.IsControl)) throw new InvalidDataException("Invalid gateway secret file.");
            return secret;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    public override string ToString() => "WindowsGatewayDeployment [redacted]";
}
