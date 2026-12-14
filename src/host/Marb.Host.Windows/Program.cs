using System.Text.Json;
using Marb.Host.Shared;
using Marb.Host.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

if (!OperatingSystem.IsWindows()) return 1;
try
{
    if (args.Length == 1 && args[0] == "probe-gateway-runtime")
    {
        var deployment = WindowsGatewayDeployment.Read(WindowsGatewayDeployment.DefaultPath);
        var ingress = WindowsIngressBinding.Read(WindowsIngressBinding.DefaultPath);
        if (ingress.ExpectedServerId != deployment.Spec.ExpectedServerId || ingress.GatewaySid != deployment.Spec.GatewaySid)
            throw new InvalidDataException("Gateway runtime identity mismatch.");
        var health = await GatewayReadinessProbe.ReadAsync(ingress, TimeProvider.System, CancellationToken.None);
        Console.WriteLine(JsonSerializer.Serialize(health, HostWire.Json));
        return 0;
    }
    if (args.Length == 1 && args[0] == "validate-gateway-runtime-service")
    {
        var deployment = WindowsGatewayDeployment.ReadForService();
        var ingress = WindowsIngressBinding.Read(WindowsIngressBinding.DefaultPath);
        using var leaf = WindowsIngressCertificateStore.LoadForService(ingress, TimeProvider.System);
        using var encryption = deployment.LoadKeyEncryptionCertificate(ingress, leaf, TimeProvider.System);
        Console.WriteLine("Gateway service runtime identity valid.");
        return 0;
    }
    if (args.Length == 2 && args[0] == "validate-gateway-runtime")
    {
        var deployment = WindowsGatewayDeployment.Read(args[1]);
        var ingress = WindowsIngressBinding.Read(WindowsIngressBinding.DefaultPath);
        using var leaf = WindowsIngressCertificateStore.CheckProvisioned(ingress, TimeProvider.System);
        using var encryption = deployment.LoadKeyEncryptionCertificate(ingress, leaf, TimeProvider.System);
        Console.WriteLine("Gateway runtime descriptor valid.");
        return 0;
    }
    if (args.Length == 2 && args[0] is "validate-ingress-config" or "validate-ingress")
    {
        var binding = WindowsIngressBinding.Read(args[1]);
        _ = binding.Addresses(requireAssigned: true);
        if (args[0] == "validate-ingress")
        {
            using var certificate = WindowsIngressCertificateStore.CheckProvisioned(binding, TimeProvider.System);
        }
        Console.WriteLine("Ingress validation passed.");
        return 0;
    }
    if (args.Length == 2 && args[0] == "validate-config")
    {
        _ = HostConfiguration.Read(args[1]);
        Console.WriteLine("Configuration valid.");
        return 0;
    }
    if (args.Length > 0)
    {
        var client = new HostPipeClient();
        HostRequest request = args[0] switch
        {
            "status" when args.Length == 1 => new(1, "status"),
            "recover" when args.Length == 1 => new(1, "recover"),
            "profile" when args.Length == 2 && Enum.TryParse<ProfileMode>(args[1], true, out var mode) &&
                Enum.GetNames<ProfileMode>().Contains(args[1], StringComparer.OrdinalIgnoreCase) => new(1, "setProfile", mode),
            _ => throw new ArgumentException("Usage: status | recover | profile auto|balanced|gaming|paused")
        };
        Console.WriteLine(JsonSerializer.Serialize(await client.SendAsync(request, CancellationToken.None), HostWire.Json));
        return 0;
    }
    var config = HostConfiguration.Load();
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
    {
        Args = [], ContentRootPath = AppContext.BaseDirectory
    });
    builder.Services.AddWindowsService(o => o.ServiceName = HostConfiguration.ServiceName);
    builder.Services.Configure<Microsoft.Extensions.Logging.EventLog.EventLogSettings>(o => o.SourceName = HostConfiguration.ServiceName);
    builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(20));
    builder.Services.AddSingleton(config);
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddSingleton<HostSupervisor>();
    builder.Services.AddSingleton<IHostPlatform>(sp => sp.GetRequiredService<HostSupervisor>());
    builder.Services.AddHostedService<HostSupervisor>(sp => sp.GetRequiredService<HostSupervisor>());
    builder.Services.AddHostedService<PipeControl>();
    using var host = builder.Build();
    await host.RunAsync();
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine("Marb host failed: " + ex.GetType().Name);
    return 1;
}
