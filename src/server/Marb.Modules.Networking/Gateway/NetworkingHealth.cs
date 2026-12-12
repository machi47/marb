using Marb.Contracts;
using Marb.Modules.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Marb.Modules.Networking.Gateway;

public sealed class NetworkingHealth(IServiceProvider services, TimeProvider clock) : IProviderHealth
{
    public string CapabilityId => "networking";
    public ValueTask<Capability> CheckAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var identity = services.GetService<GatewayIdentity>();
        if (identity is null || services.GetService<IdentityService>() is null)
            return ValueTask.FromResult(new Capability(CapabilityId, CapabilityState.Unavailable, "pairing_not_configured", "0.1"));
        if (identity.ValidUntil <= clock.GetUtcNow())
            return ValueTask.FromResult(new Capability(CapabilityId, CapabilityState.Unavailable, "ingress_certificate_expired", "0.1"));
        // A registered leaf/adapter proves configuration, not real LAN or relay qualification.
        return ValueTask.FromResult(new Capability(CapabilityId, CapabilityState.Degraded, "network_path_not_qualified", "0.1"));
    }
}
