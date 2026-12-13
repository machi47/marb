using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Marb.Contracts;
using Marb.Modules.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Marb.Modules.Authorization;

public sealed class KeyCertificateOptions
{
    public string WindowsThumbprint {get;set;}="";
    public string PfxPath {get;set;}="";
    public string PasswordFile {get;set;}="";
}
public sealed class ProtectedKeyRingOptions
{
    public bool Enabled {get;set;}
    public string KeyDirectory {get;set;}="";
    public KeyCertificateOptions Active {get;set;}=new();
    public KeyCertificateOptions[] Previous {get;set;}=[];
}

/// Explicit persistent DataProtection for encrypted provider credentials and
/// peer locator purposes. Host owns certificate provisioning and filesystem ACLs.
/// Missing configuration never generates an ephemeral or plaintext provider key.
public sealed class ProtectedKeyRing:IDisposable
{
    private readonly X509Certificate2[] certificates;
    public IDataProtectionProvider Provider {get;}
    private ProtectedKeyRing(IDataProtectionProvider provider,X509Certificate2[] certificates)
    {Provider=provider;this.certificates=certificates;}

    public static void Register(IServiceCollection services,IConfiguration configuration)
    {
        var options=configuration.GetSection("Marb:Security:KeyRing").Get<ProtectedKeyRingOptions>()??new();
        if(!options.Enabled)return; // no default credential cipher; existing feature locators remain separately gated
        services.AddSingleton(_=>Open(options));
        services.AddSingleton<IDataProtectionProvider>(sp=>sp.GetRequiredService<ProtectedKeyRing>().Provider);
        services.AddSingleton<IProviderCredentialCipher>(sp=>new DataProtectionCredentialCipher(
            sp.GetRequiredService<ProtectedKeyRing>().Provider));
    }

    public static ProtectedKeyRing Open(ProtectedKeyRingOptions options)
    {
        if(!options.Enabled||options.Active is null||options.Previous is null||options.Previous.Length>8)
            throw Invalid();
        var directory=RequireDirectory(options.KeyDirectory);
        // Use a dedicated key directory. Reject reparse points, unexpected
        // subdirectories and permissive existing key files. Never clear/recreate it.
        ValidateKeyDirectory(directory);
        var loaded=new List<X509Certificate2>();
        try
        {
            loaded.Add(Load(options.Active));
            foreach(var previous in options.Previous)loaded.Add(Load(previous));
            if(loaded.Select(c=>c.Thumbprint).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=loaded.Count)
                throw Invalid();
            var certs=loaded.ToArray();
            var provider=CreateCertificateProvider(directory,certs[0],certs.Skip(1).ToArray());
            return new ProtectedKeyRing(provider,certs);
        }
        catch
        {
            foreach(var cert in loaded)cert.Dispose();
            throw;
        }
    }

    /// Explicit composition seam for lane 12 or platform-owned certificate stores.
    /// Caller owns certificate lifetime. Same filesystem and key checks as configured mode.
    public static IDataProtectionProvider CreateCertificateProvider(string keyDirectory,X509Certificate2 active,
        IReadOnlyList<X509Certificate2>? previous=null,string applicationName="Marb.ProviderCredentials.v1")
    {
        if(applicationName is not ("Marb.ProviderCredentials.v1" or "Marb.Gateway.v1")||
           previous is {Count:>8})throw Invalid();
        var directory=RequireDirectory(keyDirectory);
        ValidateKeyDirectory(directory);
        var certs=new[]{active}.Concat(previous??Array.Empty<X509Certificate2>()).ToArray();
        if(certs.Select(x=>x.Thumbprint).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=certs.Length)throw Invalid();
        foreach(var cert in certs)
        {
            using var rsa=cert.GetRSAPrivateKey();
            if(!cert.HasPrivateKey||rsa is null||rsa.KeySize<2048)throw Invalid();
        }
        var now=DateTime.UtcNow;
        if(active.NotBefore.ToUniversalTime()>now||active.NotAfter.ToUniversalTime()<=now)throw Invalid();
        var provider=DataProtectionProvider.Create(new DirectoryInfo(directory),builder=>
            builder.SetApplicationName(applicationName).ProtectKeysWithCertificate(active)
                .UnprotectKeysWithAnyCertificate(certs));
        var probe=provider.CreateProtector("marb-security-keyring-probe-v1");
        var value=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        if(probe.Unprotect(probe.Protect(value))!=value)throw Invalid();
        ValidateKeyDirectory(directory);
        return provider;
    }

    private static void ValidateKeyDirectory(string directory)
    {
        var paths=Directory.EnumerateFileSystemEntries(directory).Take(1025).ToArray();
        if(paths.Length>1024)throw Invalid();
        foreach(var path in paths)
        {
            RequireFile(path);
            // ASP.NET stores keys by atomic rename; secure temporary files are
            // not loaded as keys and can remain briefly during another process's rotation.
            if(Path.GetExtension(path)==".tmp")continue;
            if(Path.GetExtension(path)!=".xml")throw Invalid();
            var data=ReadPrivateFile(path,256*1024);
            try
            {
                using var input=new MemoryStream(data,writable:false);
                using var reader=XmlReader.Create(input,new XmlReaderSettings
                {DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=256*1024});
                var element=XElement.Load(reader);
                if(element.Name.LocalName=="revocation")continue;
                if(element.Name.LocalName!="key"||
                   element.Descendants().Any(x=>x.Name.LocalName=="masterKey")||
                   !element.Descendants().Any(x=>x.Name.LocalName=="encryptedSecret"&&
                     ((string?)x.Attribute("decryptorType"))?.StartsWith(
                      "Microsoft.AspNetCore.DataProtection.XmlEncryption.EncryptedXmlDecryptor,",StringComparison.Ordinal)==true))
                    throw Invalid();
            }
            catch(XmlException){throw Invalid();}
            finally{CryptographicOperations.ZeroMemory(data);}
        }
    }

    private static InvalidOperationException Invalid()=>new("Protected key ring or certificate configuration is unavailable.");
    private static string RequireDirectory(string path)=>ProtectedLocalSecrets.RequireDirectory(path);
    private static string RequireFile(string path)=>ProtectedLocalSecrets.RequireFile(path);
    private static byte[] ReadPrivateFile(string path,int max)=>ProtectedLocalSecrets.ReadBytes(path,max);

    /// Canonical assembled gateway uses separate provider and locator rings.
    /// The local operator must open the exact same provider ring/application
    /// name, not a second shared ring. The old explicit shared config remains
    /// for embedding/test deployments only and cannot coexist with split keys.
    public static ProtectedKeyRing OpenForHost(IConfiguration configuration)
    {
        var section=configuration.GetSection("Marb:Security");
        var names=new[]{"ProviderKeyRingPath","LocatorKeyRingPath","KeyEncryptionCertificatePath","KeyEncryptionPasswordFile"};
        var split=names.Any(n=>section[n] is not null);
        var shared=section.GetSection("KeyRing").Get<ProtectedKeyRingOptions>()??new();
        if(!split)return Open(shared);
        if(shared.Enabled)throw Invalid();
        var provider=ProtectedLocalSecrets.RequireDirectory(section["ProviderKeyRingPath"]);
        var locator=ProtectedLocalSecrets.RequireDirectory(section["LocatorKeyRingPath"]);
        var compare=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
        static bool ContainsDirectory(string parent,string child,StringComparison cmp)
        {
            var relative=Path.GetRelativePath(parent,child);
            return !Path.IsPathRooted(relative)&&relative!=".."&&
                !relative.StartsWith(".."+Path.DirectorySeparatorChar,cmp);
        }
        if(ContainsDirectory(provider,locator,compare)||ContainsDirectory(locator,provider,compare))
            throw Invalid();
        var pfx=ProtectedLocalSecrets.ReadBytes(section["KeyEncryptionCertificatePath"],1024*1024);
        X509Certificate2? certificate=null;
        try
        {
            var passwordPath=section["KeyEncryptionPasswordFile"];
            var password=passwordPath is null?null:ProtectedLocalSecrets.ReadText(passwordPath,4096);
            certificate=X509CertificateLoader.LoadPkcs12(pfx,password,X509KeyStorageFlags.EphemeralKeySet);
            return new ProtectedKeyRing(CreateCertificateProvider(provider,certificate),[certificate]);
        }
        catch
        {
            certificate?.Dispose();
            throw;
        }
        finally{CryptographicOperations.ZeroMemory(pfx);}
    }
    private static X509Certificate2 Load(KeyCertificateOptions options)
    {
        if(options is null)throw Invalid();
        X509Certificate2 cert;
        if(OperatingSystem.IsWindows())
        {
            var thumb=options.WindowsThumbprint;
            if(thumb.Length!=40||!thumb.All(Uri.IsHexDigit)||options.PfxPath.Length!=0||options.PasswordFile.Length!=0)
                throw Invalid();
            using var store=new X509Store(StoreName.My,StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly|OpenFlags.OpenExistingOnly);
            var matches=store.Certificates.Find(X509FindType.FindByThumbprint,thumb,false);
            if(matches.Count!=1){foreach(var match in matches)match.Dispose();throw Invalid();}
            cert=matches[0];
        }
        else if(OperatingSystem.IsLinux())
        {
            if(options.WindowsThumbprint.Length!=0)throw Invalid();
            var pfx=ReadPrivateFile(options.PfxPath,128*1024);
            byte[]? passwordBytes=null;
            try
            {
                passwordBytes=ReadPrivateFile(options.PasswordFile,1024);
                var password=new UTF8Encoding(false,true).GetString(passwordBytes).TrimEnd('\r','\n');
                if(password.Length<16||password.Any(char.IsControl))throw Invalid();
                cert=X509CertificateLoader.LoadPkcs12(pfx,password,X509KeyStorageFlags.EphemeralKeySet);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pfx);
                if(passwordBytes is not null)CryptographicOperations.ZeroMemory(passwordBytes);
            }
        }
        else throw Invalid();
        try
        {
            using var rsa=cert.GetRSAPrivateKey();
            if(!cert.HasPrivateKey||rsa is null||rsa.KeySize<2048)throw Invalid();
            return cert;
        }
        catch{cert.Dispose();throw;}
    }

    public void Dispose()
    {
        foreach(var cert in certificates)cert.Dispose();
    }
}
