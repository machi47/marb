using Marb.Contracts;
using Marb.Modules.Identity;
using Microsoft.AspNetCore.Http;

namespace Marb.Modules.Networking.Gateway;

/// Uses actual lane 08 service (IssuePairingAsync/ConsumePairingAsync) instead of
/// owning any device/session records. Only the approved claimant reaches this method.
/// Internal one-time identity code is never sent to client or logged.
public sealed class IdentityPairingAuthority(IdentityService identity, IHttpContextAccessor accessor) : IPairingIdentity
{
    public async ValueTask<bool> CanInviteAsync(Principal principal, CancellationToken cancellation) =>
        await identity.CurrentRoleAsync(principal, cancellation) is IdentityRules.Admin or IdentityRules.Member;

    public async Task<SessionTokens> EnrollAndIssueAsync(Enrollment enrollment, CancellationToken cancellation)
    {
        var owner = enrollment.Owner;
        // Permissions are never trusted by identity: it revalidates live session, user,
        // household and device. Issue and consume are separate DB transactions;
        // the latter checks inviter still live and atomically persists device and session.
        var p = new Principal(owner.UserId, owner.HouseholdId, owner.DeviceId,
            Array.Empty<string>(), owner.SessionId);
        var code = await identity.IssuePairingAsync(p, enrollment.DeviceName, cancellation);
        var result = await identity.ConsumePairingAsync(code.Code,
            accessor.HttpContext?.Connection.RemoteIpAddress, cancellation);
        return result;
    }

    public Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(Principal principal, Guid userId, CancellationToken cancellation) =>
        identity.ListDevicesAsync(principal, userId, cancellation);

    public Task RevokeAsync(Principal principal, Guid deviceId, string idempotencyKey, CancellationToken cancellation) =>
        identity.RevokeDeviceAsync(principal, deviceId, cancellation);
}
