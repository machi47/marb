using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using Marb.Contracts;
using Marb.Modules.Authorization;
using Marb.Modules.Identity;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Marb.Security.Tests;

public sealed class ProtectedKeyRingTests
{
    public static bool Linux=>OperatingSystem.IsLinux();
    public static bool Windows=>OperatingSystem.IsWindows();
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
            // The actual core HostBindings uses split-ring settings. The
            // interactive operator must decrypt the exact same persisted data.
            var locator=Path.Combine(root,"locators");
            Directory.CreateDirectory(locator,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var settings=new Dictionary<string,string?>{
                ["Marb:Security:ProviderKeyRingPath"]=keys,
                ["Marb:Security:LocatorKeyRingPath"]=locator,
                ["Marb:Security:KeyEncryptionCertificatePath"]=pfx,
                ["Marb:Security:KeyEncryptionPasswordFile"]=pass};
            using(var host=ProtectedKeyRing.OpenForHost(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()))
                Assert.Equal(secret,new DataProtectionCredentialCipher(host.Provider).Unprotect(scope,"nextcloud","fixture-user",ciphertext));
            // Same files, same application name as the assembled gateway.
            using(var certificate=X509CertificateLoader.LoadPkcs12FromFile(pfx,password,X509KeyStorageFlags.EphemeralKeySet))
            {
                var gateway=DataProtectionCredentialCipher.WithCertificate(keys,certificate);
                using var host=ProtectedKeyRing.OpenForHost(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
                var operatorCipher=new DataProtectionCredentialCipher(host.Provider);
                Assert.Equal(secret,gateway.Unprotect(scope,"nextcloud","fixture-user",
                    operatorCipher.Protect(scope,"nextcloud","fixture-user",secret)));
            }
            settings["Marb:Security:LocatorKeyRingPath"]=keys;
            Assert.Throws<InvalidOperationException>(()=>ProtectedKeyRing.OpenForHost(
                new ConfigurationBuilder().AddInMemoryCollection(settings).Build()));
            settings["Marb:Security:LocatorKeyRingPath"]=locator;
            settings["Marb:Security:KeyRing:Enabled"]="true";
            Assert.Throws<InvalidOperationException>(()=>ProtectedKeyRing.OpenForHost(
                new ConfigurationBuilder().AddInMemoryCollection(settings).Build()));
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
    [Fact(Skip="Requires Linux owner-only secret file modes.",SkipUnless=nameof(Linux))]
    public void HostConnectionFileIsCanonicalAndRejectsAmbiguousOrInsecureInput()
    {
        var root=Path.Combine(Path.GetTempPath(),"marb-operator-config-fixture-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        try
        {
            var runtime=Path.Combine(root,"runtime");
            var migration=Path.Combine(root,"migration");
            const string runtimeValue="Host=127.0.0.1;Database=fixture;Username=runtime";
            const string migrationValue="Host=127.0.0.1;Database=fixture;Username=migrator";
            WritePrivate(runtime,System.Text.Encoding.UTF8.GetBytes(runtimeValue+"\n"));
            WritePrivate(migration,System.Text.Encoding.UTF8.GetBytes(migrationValue));
            var server=Guid.NewGuid();
            var settings=new Dictionary<string,string?>{
                ["Marb:Database:RuntimeConnectionFile"]=runtime,
                ["Marb:Database:MigrationConnectionFile"]=migration,
                ["Marb:Database:ExpectedServerId"]=server.ToString("D")};
            IConfiguration Config()=>new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            Assert.Equal(runtimeValue,ProtectedLocalSecrets.ReadConnection(Config(),false));
            Assert.Equal(migrationValue,ProtectedLocalSecrets.ReadConnection(Config(),true));
            ProtectedLocalSecrets.RequireConfiguredServer(Config(),server);
            Assert.Throws<InvalidOperationException>(()=>ProtectedLocalSecrets.RequireConfiguredServer(Config(),Guid.NewGuid()));
            settings["ConnectionStrings:Marb"]=runtimeValue;
            Assert.Throws<InvalidOperationException>(()=>ProtectedLocalSecrets.ReadConnection(Config(),false));
            settings.Remove("ConnectionStrings:Marb");
            File.SetUnixFileMode(runtime,UnixFileMode.UserRead|UnixFileMode.GroupRead);
            Assert.Throws<InvalidOperationException>(()=>ProtectedLocalSecrets.ReadConnection(Config(),false));
            File.SetUnixFileMode(runtime,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            var link=Path.Combine(root,"link");
            File.CreateSymbolicLink(link,runtime);
            settings["Marb:Database:RuntimeConnectionFile"]=link;
            Assert.Throws<InvalidOperationException>(()=>ProtectedLocalSecrets.ReadConnection(Config(),false));
        }
        finally{Directory.Delete(root,true);}
    }
    [Fact(Skip="Requires actual Windows filesystem ACLs.",SkipUnless=nameof(Windows))]
    [SupportedOSPlatform("windows")]
    public void WindowsPrivateAclAndSplitRingRoundTrip()
    {
        using var identity=WindowsIdentity.GetCurrent();
        var user=identity.User??throw new InvalidOperationException("Fixture identity has no SID.");
        var root=Path.Combine(Path.GetTempPath(),"marb-win-acl-fixture-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var security=new DirectorySecurity();
            security.SetOwner(user);
            security.SetAccessRuleProtection(true,false);
            security.AddAccessRule(new FileSystemAccessRule(user,FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
            new DirectoryInfo(root).SetAccessControl(security);
            var provider=Path.Combine(root,"provider");Directory.CreateDirectory(provider);
            var locator=Path.Combine(root,"locator");Directory.CreateDirectory(locator);
            var pfx=Path.Combine(root,"wrapping.pfx");
            var pass=Path.Combine(root,"wrapping.pass");
            var password=IdentityRules.NewToken();
            using(var rsa=RSA.Create(3072))
            using(var cert=new CertificateRequest("CN=synthetic Marb Windows key",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(1)))
            {
                var bytes=cert.Export(X509ContentType.Pfx,password);
                try{File.WriteAllBytes(pfx,bytes);}
                finally{CryptographicOperations.ZeroMemory(bytes);}
                File.WriteAllText(pass,password);
            }
            Assert.Equal(password,ProtectedLocalSecrets.ReadText(pass,4096));
            var settings=new Dictionary<string,string?>{
                ["Marb:Security:ProviderKeyRingPath"]=provider,
                ["Marb:Security:LocatorKeyRingPath"]=locator,
                ["Marb:Security:KeyEncryptionCertificatePath"]=pfx,
                ["Marb:Security:KeyEncryptionPasswordFile"]=pass};
            var config=new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var scope=new OwnerScope(Guid.NewGuid(),ScopeKind.PrivateUser,Guid.NewGuid());
            var synthetic=IdentityRules.NewToken();
            string ciphertext;
            using(var ring=ProtectedKeyRing.OpenForHost(config))
                ciphertext=new DataProtectionCredentialCipher(ring.Provider).Protect(scope,"nextcloud","fixture-user",synthetic);
            Assert.NotEmpty(Directory.GetFiles(provider,"*.xml"));
            using(var reopened=ProtectedKeyRing.OpenForHost(config))
                Assert.Equal(synthetic,new DataProtectionCredentialCipher(reopened.Provider).Unprotect(scope,"nextcloud","fixture-user",ciphertext));
            // An actual unexpected ACL entry must fail; do not weaken the host
            // validation to make the test work. Only fixture directory touched.
            var file=new FileInfo(pass);
            var acl=file.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid,null),
                FileSystemRights.Read,AccessControlType.Allow));
            file.SetAccessControl(acl);
            Assert.Throws<InvalidOperationException>(()=>ProtectedLocalSecrets.ReadText(pass,4096));
            Assert.Throws<InvalidOperationException>(()=>ProtectedKeyRing.OpenForHost(config));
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
