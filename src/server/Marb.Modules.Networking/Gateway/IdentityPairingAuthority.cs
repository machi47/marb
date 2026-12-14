using Marb.Contracts;
using Marb.Modules.Identity;

namespace Marb.Modules.Networking.Gateway;

/// Uses lane 08's durable approved-enrollment transaction. Only the approved
/// claimant reaches this method; pairing ID is a durable uniqueness fence.
public sealed class IdentityPairingAuthority(IdentityService identity) : IPairingIdentity
{
    public async ValueTask<bool> CanInviteAsync(Principal principal, CancellationToken cancellation) =>
        await identity.CurrentRoleAsync(principal, cancellation) is IdentityRules.Admin or IdentityRules.Member;

    public async Task<SessionTokens> EnrollAndIssueAsync(Enrollment enrollment, CancellationToken cancellation)
    {
        var owner = enrollment.Owner;
        // Permissions are never trusted by identity: it revalidates live session, user,
        // household and device in the same transaction as durable enrollment.
        var p = new Principal(owner.UserId, owner.HouseholdId, owner.DeviceId,
            Array.Empty<string>(), owner.SessionId);
        return await identity.EnrollApprovedDeviceAsync(p, enrollment.PairingId,
            enrollment.DeviceName, cancellation);
    }

    public Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(Principal principal, Guid userId, CancellationToken cancellation) =>
        identity.ListDevicesAsync(principal, userId, cancellation);

    public Task RevokeAsync(Principal principal, Guid deviceId, string idempotencyKey, CancellationToken cancellation) =>
        identity.RevokeDeviceAsync(principal, deviceId, cancellation);
}
