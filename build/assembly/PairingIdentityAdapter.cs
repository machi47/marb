using Marb.Contracts;
using Marb.Modules.Networking;
using Marb.Modules.Networking.Gateway;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Marb.Modules.Identity.NetworkingAdapter;

/// Compatibility proposal for lane 08, issue #3. No second credential issuer.
/// Forward to the current typed lane 09 authority backed by lane 08 IdentityService.
public sealed class PairingIdentityAdapter(IdentityService identity) : IPairingIdentity
{
    private readonly IdentityPairingAuthority authority = new(identity);
    public ValueTask<bool> CanInviteAsync(Principal p, CancellationToken ct) =>
        authority.CanInviteAsync(p, ct);
    public Task<SessionTokens> EnrollAndIssueAsync(Enrollment enrollment, CancellationToken ct) =>
        authority.EnrollAndIssueAsync(enrollment, ct);
    public Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(Principal p, Guid userId, CancellationToken ct) =>
        authority.ListDevicesAsync(p, userId, ct);
    public Task RevokeAsync(Principal p, Guid deviceId, string idempotencyKey, CancellationToken ct) =>
        authority.RevokeAsync(p, deviceId, idempotencyKey, ct);
    public static IServiceCollection Register(IServiceCollection services)
    {
        services.TryAddScoped<IPairingIdentity, PairingIdentityAdapter>();
        return services;
    }
}
