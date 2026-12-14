using System.Security.Cryptography;
using Marb.Networking;
using Xunit;

public sealed class CertificateStoreTests
{
    public static bool IsLinux => OperatingSystem.IsLinux();

    [Fact(Skip = "Linux/WSL PFX store; Windows uses the host service certificate store.",
        SkipUnless = nameof(IsLinux))]
    public async Task ExplicitProvisionAndStableReloadNeverOverwrite()
    {
        var root = Path.Combine(Path.GetTempPath(), "marb-ingress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var file = Path.Combine(root, "ingress.pfx");
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var clock = TimeProvider.System;
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await Assert.ThrowsAsync<FileNotFoundException>(() => IngressCertificateStore.LoadExistingAsync(file, password, clock, ct));
            Assert.False(File.Exists(file));
            var pin = await IngressCertificateStore.CreateNewAsync(file, "https://127.0.0.1:8443", password, clock, ct);
            var before = await File.ReadAllBytesAsync(file, ct);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
            using (var loaded = await IngressCertificateStore.LoadExistingAsync(file, password, clock, ct))
            {
                Assert.True(loaded.HasPrivateKey);
                Assert.Equal(pin, Convert.ToHexString(SHA256.HashData(loaded.RawData)).ToLowerInvariant());
            }
            using (var restarted = await IngressCertificateStore.LoadExistingAsync(file, password, clock, ct))
                Assert.Equal(pin, Convert.ToHexString(SHA256.HashData(restarted.RawData)).ToLowerInvariant());
            await Assert.ThrowsAsync<IOException>(() => IngressCertificateStore.CreateNewAsync(file, "https://127.0.0.1:8443", password, clock, ct));
            await Assert.ThrowsAnyAsync<CryptographicException>(() => IngressCertificateStore.LoadExistingAsync(file,
                Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), clock, ct));
            Assert.Equal(before, await File.ReadAllBytesAsync(file, ct));
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => IngressCertificateStore.LoadExistingAsync(file, password, clock, ct));
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var link = Path.Combine(root, "linked.pfx");
            File.CreateSymbolicLink(link, file);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => IngressCertificateStore.LoadExistingAsync(link, password, clock, ct));
            Assert.Empty(Directory.EnumerateFiles(root, "*.tmp"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
