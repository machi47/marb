using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Marb.Modules.Networking;

namespace Marb.Networking;

/// <summary>
/// Linux/WSL ingress key persistence in a host-provisioned 0700 directory.
/// Creation is explicit and never overwrites; normal start only loads. Password
/// comes from the host's protected secret store, never CLI arguments/config/logs.
/// Windows native TLS uses an ACL-protected service-account certificate store
/// supplied by lane 02 (Schannel cannot reliably use ephemeral private keys).
/// </summary>
public static class IngressCertificateStore
{
    private const int MaxBytes = 256 * 1024;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;

    private static string Validate(string path, string password)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Use the host's protected Windows certificate store.");
        if (password is null || password.Length is < 32 or > 256 || password.Any(char.IsControl))
            throw new ArgumentException("A protected high-entropy PFX password is required.");
        if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path ||
            Path.GetExtension(path) != ".pfx")
            throw new ArgumentException("An absolute normalized PFX path is required.");
        var directory = new DirectoryInfo(Path.GetDirectoryName(path)!);
        if (!directory.Exists || File.GetUnixFileMode(directory.FullName) != PrivateDirectory)
            throw new UnauthorizedAccessException("Ingress directory must be host-provisioned mode 0700.");
        for (DirectoryInfo? part = directory; part is not null; part = part.Parent)
            if ((part.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Linked ingress paths are prohibited.");
        return path;
    }

    private static void CheckFile(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("Existing ingress certificate is missing.");
        if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
            File.GetUnixFileMode(path) != PrivateFile)
            throw new UnauthorizedAccessException("Ingress key must be a regular protected mode 0600 file.");
    }

    /// <summary>Only fresh, explicit host installation may call this. Existing
    /// identity is never overwritten, including concurrent provisioning.</summary>
    public static async Task<string> CreateNewAsync(string path, string origin, string password,
        TimeProvider clock, CancellationToken cancellation = default)
    {
        path = Validate(path, password);
        if (File.Exists(path) || Directory.Exists(path))
            throw new IOException("Ingress certificate already exists.");
        cancellation.ThrowIfCancellationRequested();
        using var cert = Ingress.CreateLocalCertificate(origin, clock);
        var bytes = cert.Export(X509ContentType.Pkcs12, password);
        var temp = Path.Combine(Path.GetDirectoryName(path)!, ".ingress-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            if (bytes.Length > MaxBytes) throw new IOException("Ingress certificate too large.");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                Share = FileShare.None, Options = FileOptions.Asynchronous | FileOptions.WriteThrough,
                UnixCreateMode = PrivateFile };
            await using (var stream = new FileStream(temp, options))
            {
                await stream.WriteAsync(bytes, cancellation);
                await stream.FlushAsync(cancellation);
                stream.Flush(flushToDisk: true);
            }
            cancellation.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: false);
            return Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    /// <summary>Normal startup. Missing, damaged, expired or wrong-password key
    /// is an error, never implicit key regeneration. The caller owns disposal.</summary>
    public static async Task<X509Certificate2> LoadExistingAsync(string path, string password,
        TimeProvider clock, CancellationToken cancellation = default)
    {
        path = Validate(path, password);
        CheckFile(path);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length is <= 0 or > MaxBytes) throw new IOException("Invalid ingress certificate size.");
        var bytes = new byte[checked((int)stream.Length)];
        try
        {
            await stream.ReadExactlyAsync(bytes, cancellation);
            if (stream.Length != bytes.Length) throw new IOException("Ingress certificate changed while reading.");
            cancellation.ThrowIfCancellationRequested();
            var cert = X509CertificateLoader.LoadPkcs12(bytes, password, X509KeyStorageFlags.EphemeralKeySet);
            var now = clock.GetUtcNow().UtcDateTime;
            if (!cert.HasPrivateKey || cert.NotBefore.ToUniversalTime() > now || cert.NotAfter.ToUniversalTime() <= now)
            {
                cert.Dispose();
                throw new CryptographicException("Ingress certificate unavailable or expired.");
            }
            return cert;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
