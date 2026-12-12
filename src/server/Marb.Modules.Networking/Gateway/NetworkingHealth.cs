using Marb.Contracts;
using Marb.Modules.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Marb.Modules.Networking.Gateway;

public sealed class NetworkingHealth(IServiceProvider services, GatewayState state) : IProviderHealth
{
    public string CapabilityId => "networking";
    public async ValueTask<Capability> CheckAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (services.GetService<IdentityService>() is null || await state.ResolveAsync(cancellationToken) is null)
            return new Capability(CapabilityId, CapabilityState.Unavailable, "pairing_or_canonical_identity_unavailable", "0.1");
        // A registered leaf/adapter proves configuration, not real LAN or relay qualification.
        return new Capability(CapabilityId, CapabilityState.Degraded, "network_path_not_qualified", "0.1");
    }
}
