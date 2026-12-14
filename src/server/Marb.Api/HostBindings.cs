using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection.Extensions;
#if MARB_NETWORKING_MODULE
using Marb.Modules.Networking.Gateway;
#endif
#if MARB_HOST_MODULE
using Marb.Host.Shared;
using Marb.Contracts;
#endif

/// Host-provisioned configuration only. Never create a plaintext key ring, generate
/// a surprise certificate, infer a public listener, or grant an unconditional permit.
/// Explicit Program.Build configure hooks remain available for verified host/test adapters.
internal sealed class HostBindings : IDisposable
{
    private readonly List<X509Certificate2> certificates = [];
    public static bool HasKeyConfiguration(IConfiguration configuration)
    {
        var section=configuration.GetSection("Marb:Security");
        return !string.IsNullOrWhiteSpace(section["ProviderKeyRingPath"]) &&
            !string.IsNullOrWhiteSpace(section["LocatorKeyRingPath"]) &&
            !string.IsNullOrWhiteSpace(section["KeyEncryptionCertificatePath"]);
    }
    public static HostBindings Configure(WebApplicationBuilder builder,IReadOnlyList<Marb.Core.IMarbModule> modules,
        WindowsGatewayService? windowsService=null)
    {
        var binding=new HostBindings();
        try
        {
            if(windowsService is not null)
            {
#if MARB_HOST_MODULE && MARB_NETWORKING_MODULE
                if(!modules.Any(m=>m.Id=="host")||!modules.Any(m=>m.Id=="networking"))
                    throw new InvalidOperationException("Windows service requires the host and networking modules.");
                var certs=windowsService.LoadCertificates();
                binding.certificates.Add(certs.Ingress);
                binding.certificates.Add(certs.Encryption);
                binding.ConfigureKeys(builder,certs.Encryption);
                builder.ConfigurePrivateMarbIngress(certs.Origin,certs.Addresses,certs.Ingress,certs.ExpectedId);
#else
                throw new InvalidOperationException("Windows service composition is not compiled.");
#endif
            }
            else
            {
                binding.ConfigureKeys(builder);
                if(modules.Any(m=>m.Id=="networking")) binding.ConfigureIngress(builder);
                else if(builder.Configuration.GetSection("Marb:Ingress").GetChildren().Any())
                    throw new InvalidOperationException("Ingress configuration requires the networking module.");
            }
            if(modules.Any(m=>m.Id=="host")) binding.ConfigureHost(builder);
            else if(builder.Configuration.GetValue<bool>("Marb:Host:WindowsPipeEnabled"))
                throw new InvalidOperationException("Windows pipe configuration requires the host module.");
            return binding;
        }
        catch { binding.Dispose(); throw; }
    }
    private void ConfigureKeys(WebApplicationBuilder builder,X509Certificate2? approvedServiceKey=null)
    {
        var section=builder.Configuration.GetSection("Marb:Security");
        if(!section.GetChildren().Any()) return;
        // Unrelated settings may exist; partial key material is always rejected.
        var names=new[]{"ProviderKeyRingPath","LocatorKeyRingPath","KeyEncryptionCertificatePath","KeyEncryptionPasswordFile"};
        var split=names.Any(n=>section[n] is not null);
        if(section.GetValue<bool>("KeyRing:Enabled"))
            throw new InvalidOperationException("Gateway requires separate protected provider and locator key rings; configure the explicit split-ring settings, not the shared operator ring.");
        if(!split) return;
        if(!HasKeyConfiguration(builder.Configuration))
            throw new InvalidOperationException("All protected key ring settings are required.");
#if MARB_SECURITY_MODULES
        var provider=ProtectedPath(section["ProviderKeyRingPath"],directory:true);
        var locator=ProtectedPath(section["LocatorKeyRingPath"],directory:true);
        var comparer=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
        static bool ContainsDirectory(string parent,string child,StringComparison cmp)
        {
            var relative=Path.GetRelativePath(parent,child);
            return !Path.IsPathRooted(relative) && relative!=".." &&
                !relative.StartsWith(".."+Path.DirectorySeparatorChar,cmp);
        }
        if(ContainsDirectory(provider,locator,comparer) || ContainsDirectory(locator,provider,comparer))
            throw new InvalidOperationException("Provider and locator key rings must be separate.");
        var cert=approvedServiceKey??LoadCertificate(section["KeyEncryptionCertificatePath"],section["KeyEncryptionPasswordFile"]);
        var now=DateTime.UtcNow;
        if(cert.NotBefore.ToUniversalTime()>now || cert.NotAfter.ToUniversalTime()<=now || cert.GetRSAPrivateKey() is not { } key)
            throw new InvalidOperationException("A current RSA key-encryption certificate is required.");
        key.Dispose();
        // Use the security owner's checked factory for BOTH rings; eager validation
        // rejects existing unwrapped XML and verifies persisted encryption before serving.
        var locatorProvider=Marb.Modules.Authorization.ProtectedKeyRing.CreateCertificateProvider(
            locator,cert,applicationName:"Marb.Gateway.v1");
        var credentialCipher=Marb.Modules.Authorization.DataProtectionCredentialCipher.WithCertificate(provider,cert);
        builder.Services.AddSingleton<IDataProtectionProvider>(locatorProvider);
        builder.Services.AddSingleton<Marb.Modules.Authorization.IProviderCredentialCipher>(credentialCipher);
#else
        throw new InvalidOperationException("Protected provider keys require the security modules.");
#endif
    }
    private void ConfigureIngress(WebApplicationBuilder builder)
    {
        var section=builder.Configuration.GetSection("Marb:Ingress");
        if(!section.GetChildren().Any()) return;
#if MARB_NETWORKING_MODULE
        var origin=section["Origin"];
        var addresses=section.GetSection("Addresses").Get<string[]>();
        if(string.IsNullOrWhiteSpace(origin) || addresses is null || addresses.Length is <1 or >16)
            throw new InvalidOperationException("Explicit ingress origin and private addresses are required.");
        var parsed=new List<IPAddress>();
        foreach(var address in addresses)
        {
            if(!IPAddress.TryParse(address,out var ip))
                throw new InvalidOperationException("Invalid ingress address.");
            parsed.Add(ip);
        }
        Guid? expected=null;
        if(section["ExpectedServerId"] is string raw)
        {
            if(!Guid.TryParseExact(raw,"D",out var id) || id==Guid.Empty)
                throw new InvalidOperationException("Invalid expected server identity.");
            expected=id;
        }
        var cert=LoadCertificate(section["CertificatePath"],section["PasswordFile"]);
        if(certificates.Take(certificates.Count-1).Any(previous=>
            previous.GetPublicKey().AsSpan().SequenceEqual(cert.GetPublicKey())))
            throw new InvalidOperationException("Ingress and key-encryption certificates require distinct keys.");
        builder.ConfigurePrivateMarbIngress(origin,parsed,cert,expected);
#else
        throw new InvalidOperationException("Private ingress is not compiled.");
#endif
    }
    private void ConfigureHost(WebApplicationBuilder builder)
    {
#if MARB_HOST_MODULE
        if(!builder.Configuration.GetValue<bool>("Marb:Host:WindowsPipeEnabled")) return;
        if(!OperatingSystem.IsWindows())
            throw new InvalidOperationException("The configured Windows host pipe requires Windows.");
        builder.Services.TryAddSingleton<IHostPlatform,WindowsHostPipeClient>();
        builder.Services.TryAddSingleton<CoreWorkloadPolicy>(sp=>new(
            sp.GetRequiredService<IHostPlatform>(),
            sp.GetService<TimeProvider>()??TimeProvider.System,
            new Dictionary<string,WorkloadKind>(StringComparer.Ordinal)
            {
                ["marb.jobs"]=WorkloadKind.CpuBackground,
                ["compression"]=WorkloadKind.Transcode,
                ["media.url_import"]=WorkloadKind.DiskBackground,
                ["media.playback.transcode"]=WorkloadKind.Transcode
            }));
        builder.Services.TryAddSingleton<IWorkloadPolicy>(sp=>sp.GetRequiredService<CoreWorkloadPolicy>());
#if MARB_COMPRESSION_MODULE
        builder.Services.TryAddSingleton<Marb.Modules.Compression.ICompressionWorkloadSignal>(sp=>
            new CompressionSignal(sp.GetRequiredService<CoreWorkloadPolicy>()));
#endif
#else
        throw new InvalidOperationException("Host adapter is not compiled.");
#endif
    }
#if MARB_HOST_MODULE && MARB_COMPRESSION_MODULE
    private sealed class CompressionSignal(CoreWorkloadPolicy policy):Marb.Modules.Compression.ICompressionWorkloadSignal
    {
        public ValueTask<bool> MayContinueAsync(CancellationToken ct)=>policy.MayContinueAsync("compression",ct);
    }
#endif
    private X509Certificate2 LoadCertificate(string? path,string? passwordPath)
    {
        var certificatePath=ProtectedPath(path,directory:false);
        var password=passwordPath is null?null:ReadSecretFile(passwordPath,4096);
        if(new FileInfo(certificatePath).Length is <1 or >1024*1024)
            throw new InvalidOperationException("Invalid host certificate file size.");
        try
        {
            var certificate=X509CertificateLoader.LoadPkcs12FromFile(certificatePath,password,
                X509KeyStorageFlags.EphemeralKeySet);
            if(!certificate.HasPrivateKey)
            { certificate.Dispose(); throw new InvalidOperationException("Host certificate has no private key."); }
            certificates.Add(certificate);
            return certificate;
        }
        catch(System.Security.Cryptography.CryptographicException)
        { throw new InvalidOperationException("Host certificate could not be loaded."); }
    }
    internal static string ReadSecretFile(string path,int maximumBytes)
    {
        var full=ProtectedPath(path,directory:false);
        if(maximumBytes is <1 or >16384 || new FileInfo(full).Length<1 || new FileInfo(full).Length>maximumBytes)
            throw new InvalidOperationException("Invalid protected secret file size.");
        using var stream=new FileStream(full,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length<1 || stream.Length>maximumBytes)
            throw new InvalidOperationException("Invalid protected secret file size.");
        var buffer=new byte[maximumBytes+1];
        var count=0;
        try
        {
            while(count<buffer.Length)
            {
                var read=stream.Read(buffer,count,buffer.Length-count);
                if(read==0) break;
                count+=read;
            }
            if(count>maximumBytes) throw new InvalidOperationException("Invalid protected secret file size.");
            var value=new System.Text.UTF8Encoding(false,true).GetString(buffer,0,count).TrimEnd('\r','\n');
            if(value.Length==0 || value.Any(char.IsControl)) throw new InvalidOperationException("Invalid protected secret.");
            return value;
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
    private static string ProtectedPath(string? value,bool directory)
    {
        if(string.IsNullOrWhiteSpace(value)||!Path.IsPathFullyQualified(value))
            throw new InvalidOperationException("Host-managed absolute path required.");
        var full=Path.GetFullPath(value);
        if(directory ? !Directory.Exists(full) : !File.Exists(full))
            throw new InvalidOperationException("Host-managed path is absent.");
        FileSystemInfo info=directory?new DirectoryInfo(full):new FileInfo(full);
        if((info.Attributes&FileAttributes.ReparsePoint)!=0)
            throw new InvalidOperationException("Host-managed path cannot be a symbolic link.");
        // Ancestors cannot be reparse points. Windows ACL ownership remains an installer gate.
        for(var current=directory?((DirectoryInfo)info).Parent:((FileInfo)info).Directory;
            current is not null;current=current.Parent)
            if((current.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new InvalidOperationException("Host-managed path has a symbolic-link ancestor.");
        if(!OperatingSystem.IsWindows())
        {
            const UnixFileMode other=UnixFileMode.GroupRead|UnixFileMode.GroupWrite|UnixFileMode.GroupExecute|
                UnixFileMode.OtherRead|UnixFileMode.OtherWrite|UnixFileMode.OtherExecute;
            if((File.GetUnixFileMode(full)&other)!=0 ||
                !directory && (File.GetUnixFileMode(Path.GetDirectoryName(full)!)&other)!=0)
                throw new InvalidOperationException("Host-managed secret and its directory must be private.");
        }
        return full;
    }
    public void Dispose()
    {
        foreach(var certificate in certificates) certificate.Dispose();
        certificates.Clear();
    }
}
