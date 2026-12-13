using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Marb.Contracts;
using Marb.Modules.Authorization;
using Marb.Modules.Identity;
using Xunit;

namespace Marb.Security.Tests;

public sealed class ProtectedKeyRingTests
{
    public static bool Linux=>OperatingSystem.IsLinux();
    [Fact]
    public void UnconfiguredKeyRingFailsClosed()=>
        Assert.Throws<InvalidOperationException>(()=>ProtectedKeyRing.Open(new ProtectedKeyRingOptions()));
    [Fact(Skip="Requires real Linux owner-only file modes and local PFX.",SkipUnless=nameof(Linux))]
    public void PersistentEncryptedKeyRingRestartsAndRejectsInsecureDirectory()
    {
        var root=Path.Combine(Path.GetTempPath(),"marb-keyring-fixture-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        try
        {
            var keys=Path.Combine(root,"keys");
            Directory.CreateDirectory(keys,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var pfx=Path.Combine(root,"wrapping.pfx");var pass=Path.Combine(root,"wrapping.pass");
            var password=IdentityRules.NewToken();
            using(var rsa=RSA.Create(3072))
            using(var cert=new CertificateRequest("CN=synthetic Marb key encryption",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(1)))
            {
                WritePrivate(pfx,cert.Export(X509ContentType.Pfx,password));
                WritePrivate(pass,System.Text.Encoding.UTF8.GetBytes(password));
            }
            var options=new ProtectedKeyRingOptions{Enabled=true,KeyDirectory=keys,
                Active=new KeyCertificateOptions{PfxPath=pfx,PasswordFile=pass}};
            var scope=new OwnerScope(Guid.NewGuid(),ScopeKind.PrivateUser,Guid.NewGuid());
            var secret=IdentityRules.NewToken();string ciphertext;
            using(var ring=ProtectedKeyRing.Open(options))
                ciphertext=new DataProtectionCredentialCipher(ring.Provider).Protect(scope,"nextcloud","fixture-user",secret);
            Assert.NotEqual(secret,ciphertext);
            var keyFiles=Directory.GetFiles(keys,"*.xml");
            Assert.NotEmpty(keyFiles);
            foreach(var file in keyFiles)
            {
                var xml=File.ReadAllText(file);
                Assert.Contains("encryptedSecret",xml);
                Assert.DoesNotContain("<masterKey",xml);
                Assert.DoesNotContain(secret,xml);
            }
            using(var reopened=ProtectedKeyRing.Open(options))
                Assert.Equal(secret,new DataProtectionCredentialCipher(reopened.Provider).Unprotect(scope,"nextcloud","fixture-user",ciphertext));
            var badKey=Path.Combine(keys,"key-fixture-unencrypted.xml");
            WritePrivate(badKey,System.Text.Encoding.UTF8.GetBytes("<key><descriptor><masterKey>fixture</masterKey></descriptor></key>"));
            Assert.Throws<InvalidOperationException>(()=>ProtectedKeyRing.Open(options));
            File.Delete(badKey);
            File.SetUnixFileMode(keys,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute|UnixFileMode.OtherRead);
            Assert.Throws<InvalidOperationException>(()=>ProtectedKeyRing.Open(options));
            File.SetUnixFileMode(keys,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            File.SetUnixFileMode(pass,UnixFileMode.UserRead|UnixFileMode.GroupRead);
            Assert.Throws<InvalidOperationException>(()=>ProtectedKeyRing.Open(options));
        }
        finally{Directory.Delete(root,true);}
    }
    private static void WritePrivate(string path,byte[] bytes)
    {
        try
        {
            using var file=new FileStream(path,new FileStreamOptions{Mode=FileMode.CreateNew,Access=FileAccess.Write,
                UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite});
            file.Write(bytes);file.Flush(true);
        }
        finally{CryptographicOperations.ZeroMemory(bytes);}
    }
}
