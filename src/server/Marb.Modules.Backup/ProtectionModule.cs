using Marb.Contracts;
using Marb.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Marb.Modules.Backup;

public sealed class ProtectionModule : IMarbModule
{
    public string Id => "protection";
    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(ProtectionOptions.Load(configuration));
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.TryAddSingleton<IProtectionStatusSource, FileProtectionStatusSource>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProviderHealth, BackupCapability>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProviderHealth, ReplicationCapability>());
    }
    public void MapEndpoints(RouteGroupBuilder routes)
    {
        routes.MapGet("/backups/status", (HttpContext http, ProtectionOptions options, IProtectionStatusSource source) =>
            GetStatusAsync(http, options, source, ProtectionKind.Backup));
        routes.MapGet("/replication/status", (HttpContext http, ProtectionOptions options, IProtectionStatusSource source) =>
            GetStatusAsync(http, options, source, ProtectionKind.Replication));
    }
    public static async Task<ProtectionReport> GetStatusAsync(HttpContext http, ProtectionOptions options,
        IProtectionStatusSource source, ProtectionKind kind)
    {
        var ct = http.RequestAborted;
        // Never expose global host status to any household except the configured physical server household.
        // Existing 08 authorization maps these write keys to current household administrator role;
        // read keys permit ordinary members. Dedicated admin-read keys proposed in issue #21.
        var operation = kind switch
        {
            ProtectionKind.Backup => "backups.write",
            ProtectionKind.Replication => "replication.write",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var scope = new OwnerScope(options.HouseholdId, ScopeKind.HouseholdLibrary, options.HouseholdId);
        await ModuleComposition.RequireScopeAsync(http, scope, operation);
        http.Response.Headers["Cache-Control"] = "no-store";
        return await source.ReadAsync(kind, ct);
    }
}

// Capability endpoint is not admin-only; avoid disclosing actual backup/peer state to ordinary users.
// No Available assertion until provider-level recovery and receiver controls are qualified.
public sealed class BackupCapability(ProtectionOptions options) : IProviderHealth
{
    public string CapabilityId => "backups";
    public ValueTask<Capability> CheckAsync(CancellationToken cancellationToken) => ValueTask.FromResult(
        new Capability(CapabilityId, options.Enabled ? CapabilityState.Degraded : CapabilityState.Unavailable,
            options.Enabled ? "Read-only export status; full server recovery not qualified." : "Host protection is not configured.", "1"));
}
public sealed class ReplicationCapability(ProtectionOptions options) : IProviderHealth
{
    public string CapabilityId => "replication";
    public ValueTask<Capability> CheckAsync(CancellationToken cancellationToken) => ValueTask.FromResult(
        new Capability(CapabilityId, options.Enabled ? CapabilityState.Degraded : CapabilityState.Unavailable,
            options.Enabled ? "Read-only sender status; receiver enforcement not qualified." : "Host protection is not configured.", "1"));
}
