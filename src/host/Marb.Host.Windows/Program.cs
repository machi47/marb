using System.Text.Json;
using Marb.Host.Shared;
using Marb.Host.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

if (!OperatingSystem.IsWindows()) return 1;
try
{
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
