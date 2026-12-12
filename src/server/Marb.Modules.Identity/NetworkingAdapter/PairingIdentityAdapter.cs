using System.Text.Json;
using Marb.Contracts;
using Marb.Modules.Networking;
using Marb.Modules.Networking.Gateway;
using Microsoft.Extensions.DependencyInjection;

namespace Marb.Modules.Identity.NetworkingAdapter;

public sealed class PairingIdentityAdapter(IdentityService identity):IPairingIdentity
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async ValueTask<bool> CanInviteAsync(Principal p,CancellationToken ct)=>
        await identity.CurrentRoleAsync(p,ct) is not null;
    public async Task<JsonElement> EnrollAndIssueAsync(Enrollment enrollment,CancellationToken ct)
    {
        var o=enrollment.Owner;
        var p=new Principal(o.UserId,o.HouseholdId,o.DeviceId,Array.Empty<string>(),o.SessionId);
        var result=await identity.EnrollApprovedDeviceAsync(p,enrollment.PairingId,enrollment.DeviceName,ct);
        return JsonSerializer.SerializeToElement(result,Json);
    }
    public async Task<JsonElement> ListDevicesAsync(Principal p,CancellationToken ct)=>
        JsonSerializer.SerializeToElement(await identity.ListDevicesAsync(p,p.UserId,ct),Json);
    public Task RevokeAsync(Principal p,Guid deviceId,string idempotencyKey,CancellationToken ct)
    {
        // Revocation is a monotonic idempotent operation; repeated request has no new effect.
        if(string.IsNullOrWhiteSpace(idempotencyKey)||idempotencyKey.Length>128)throw IdentityRules.Bad();
        return identity.RevokeDeviceAsync(p,deviceId,ct);
    }
    public static IServiceCollection Register(IServiceCollection services)=>
        services.AddSingleton<IPairingIdentity,PairingIdentityAdapter>();
}
