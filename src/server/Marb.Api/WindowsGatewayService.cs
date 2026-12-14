using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
#if MARB_HOST_MODULE && MARB_NETWORKING_MODULE
using Marb.Host.Shared;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.AspNetCore.Hosting;
#endif

/// The SCM process is intentionally a different configuration mode of the
/// SAME gateway executable, not a second server. The only accepted arguments
/// are those emitted by the host-owned Prepare-MarbGateway registration.
/// Ordinary console/maintenance mode cannot select the machine descriptor.
internal sealed class WindowsGatewayService
{
    internal const string EnabledKey="Marb:Host:WindowsServiceEnabled";
    internal const string PathKey="Marb:Host:WindowsConfigurationPath";
    internal const string BindingKey="Marb:Ingress:WindowsBindingPath";
    private const string EnableArgument="--"+EnabledKey+"=true";
    private const string PathArgument="--"+PathKey+"=";
    private WindowsGatewayService() {}
    public static bool Requested(string[] args)=>args.Any(a=>
        a.Contains(EnabledKey,StringComparison.OrdinalIgnoreCase) ||
        a.Contains(PathKey,StringComparison.OrdinalIgnoreCase) ||
        a.Contains(BindingKey,StringComparison.OrdinalIgnoreCase));

    // No alternate paths, extra options, environment overrides or service mode
    // selected from appsettings. This parser does not read filesystem secrets.
    internal static void RequireArguments(string[] args,string canonicalPath)
    {
        if(args.Length!=2 || !string.Equals(args[0],EnableArgument,StringComparison.Ordinal) ||
            !args[1].StartsWith(PathArgument,StringComparison.Ordinal) ||
            !string.Equals(args[1][PathArgument.Length..],canonicalPath,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid Windows gateway service arguments.");
    }
    public static void RejectAmbient(IConfiguration configuration)
    {
        if(configuration[EnabledKey] is not null || configuration[PathKey] is not null ||
            configuration[BindingKey] is not null)
            throw new InvalidOperationException("Windows gateway service settings require explicit SCM startup.");
    }
    public static WindowsGatewayService? Select(string[] args,bool explicitComposition)
    {
        if(!Requested(args)) return null;
        if(explicitComposition) throw new InvalidOperationException("SCM startup cannot use an alternate composition.");
#if MARB_HOST_MODULE && MARB_NETWORKING_MODULE
        RequireArguments(args,WindowsGatewayDeployment.DefaultPath);
        if(!OperatingSystem.IsWindows() || !WindowsServiceHelpers.IsWindowsService())
            throw new InvalidOperationException("Gateway service mode requires the Windows service manager.");
        return LoadForService();
#else
        throw new InvalidOperationException("The compiled gateway lacks the Windows host and networking modules.");
#endif
    }
#if MARB_HOST_MODULE && MARB_NETWORKING_MODULE
    private WindowsGatewayDeployment deployment=null!;
    private WindowsIngressBinding ingress=null!;
    [SupportedOSPlatform("windows")]
    private static WindowsGatewayService LoadForService()
    {
        // Both peer readers check exact service identity and protected host paths.
        var deployment=WindowsGatewayDeployment.ReadForService();
        var ingress=WindowsIngressBinding.Read(WindowsIngressBinding.DefaultPath);
        if(ingress.ExpectedServerId!=deployment.Spec.ExpectedServerId ||
            !string.Equals(ingress.GatewaySid,deployment.Spec.GatewaySid,StringComparison.Ordinal))
            throw new InvalidOperationException("Gateway descriptor and ingress identity differ.");
        _=ingress.Addresses(requireAssigned:true);
        return new WindowsGatewayService {deployment=deployment,ingress=ingress};
    }
#endif
    public WebApplicationBuilder CreateBuilder()
    {
#if MARB_HOST_MODULE && MARB_NETWORKING_MODULE
        if(!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        // Stable immutable executable directory; never System32/current-directory
        // appsettings or user environment configuration. Explicit production host.
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args=[],
            EnvironmentName=Environments.Production,
            ApplicationName=typeof(Program).Assembly.GetName().Name,
            ContentRootPath=AppContext.BaseDirectory
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(deployment.ConfigurationValues());
        builder.WebHost.UseSetting(WebHostDefaults.PreventHostingStartupKey,"true");
        builder.Services.AddWindowsService(options=>options.ServiceName="MarbGateway");
        return builder;
#else
        throw new InvalidOperationException("Windows gateway service is not compiled.");
#endif
    }

    public (string Origin,IReadOnlyList<System.Net.IPAddress> Addresses,Guid ExpectedId,
        X509Certificate2 Ingress,X509Certificate2 Encryption) LoadCertificates()
    {
#if MARB_HOST_MODULE && MARB_NETWORKING_MODULE
        if(!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var leaf=WindowsIngressCertificateStore.LoadForService(ingress,TimeProvider.System);
        try
        {
            var addresses=ingress.Addresses(requireAssigned:true);
            var key=deployment.LoadKeyEncryptionCertificate(ingress,leaf,TimeProvider.System);
            return (ingress.Origin,addresses,deployment.Spec.ExpectedServerId,leaf,key);
        }
        catch {leaf.Dispose();throw;}
#else
        throw new InvalidOperationException("Windows gateway service is not compiled.");
#endif
    }
}
