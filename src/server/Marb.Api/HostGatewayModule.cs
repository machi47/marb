#if MARB_HOST_MODULE
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Marb.Contracts;
using Marb.Core;
using Marb.Host.Shared;
using Microsoft.Extensions.DependencyInjection.Extensions;

public sealed record HostProfileRequest(string Profile);
public sealed record HostPublicStatus(DateTimeOffset ObservedAt,bool Ready,bool DiskWritable,
    long? FreeBytes,long? TotalBytes,string RequestedProfile,string EffectiveProfile,
    bool GameDetected,bool DetectionAvailable,int BackgroundConcurrency);

/// Exposes narrow host operations, never a raw IPC proxy or command executor.
/// Lane 08 must explicitly authorize host.read/host.manage for household admins.
public sealed class HostGatewayModule:IMarbModule
{
    public string Id=>"host";
    public void RegisterServices(IServiceCollection services,IConfiguration configuration)
    {
        services.AddScoped<IProviderHealth>(sp=>new HostHealth(sp));
    }
    public void MapEndpoints(RouteGroupBuilder routes)
    {
        routes.MapGet("/host/status",(Func<HttpContext,Task<HostPublicStatus>>)GetAsync).WithName("GetHostStatus")
            .Produces<HostPublicStatus>(200).Produces<Problem>(401,"application/problem+json")
            .Produces<Problem>(403,"application/problem+json").Produces<Problem>(503,"application/problem+json");
        routes.MapPut("/host/profile",SetAsync).WithName("SetHostProfile")
            .Produces<HostPublicStatus>(200).Produces<Problem>(400,"application/problem+json")
            .Produces<Problem>(401,"application/problem+json").Produces<Problem>(403,"application/problem+json")
            .Produces<Problem>(409,"application/problem+json").Produces<Problem>(503,"application/problem+json")
            .WithMetadata(new MarbRequestBodyLimit(4096));
    }
    private static async Task<(Principal Principal,OwnerScope Scope)> AuthorizeAsync(HttpContext http,string operation)
    {
        var p=await http.RequestServices.GetRequiredService<ICurrentPrincipal>().GetAsync(http.RequestAborted);
        if(p is null || !p.IsValid) throw new MarbException(401,"unauthenticated","A valid Marb session is required.");
        var scope=new OwnerScope(p.HouseholdId,ScopeKind.HouseholdLibrary,p.HouseholdId);
        var authorized=await ModuleComposition.RequireScopeAsync(http,scope,operation);
        if(authorized.UserId!=p.UserId || authorized.SessionId!=p.SessionId)
            throw new MarbException(403,"forbidden","Access is not permitted.");
        return (authorized,scope);
    }
    private static IHostPlatform Platform(HttpContext http)=>http.RequestServices.GetService<IHostPlatform>()
        ??throw new MarbException(503,"host_unavailable","Host control is unavailable.");
    private static HostPublicStatus Project(HostSnapshot s)
    {
        var age=DateTimeOffset.UtcNow-s.ObservedAt;
        var policyAge=DateTimeOffset.UtcNow-s.Policy.ObservedAt;
        if(!s.Initialized || age<TimeSpan.FromSeconds(-5) || age>TimeSpan.FromSeconds(15) ||
            policyAge<TimeSpan.FromSeconds(-5) || policyAge>TimeSpan.FromSeconds(15) ||
            !Enum.IsDefined(s.Policy.Requested) || !Enum.IsDefined(s.Policy.Effective) ||
            s.Disk.FreeBytes<0 || s.Disk.TotalBytes<0 ||
            (s.Disk.FreeBytes.HasValue && s.Disk.TotalBytes.HasValue && s.Disk.FreeBytes>s.Disk.TotalBytes) ||
            s.Policy.BackgroundConcurrency is <0 or >64)
            throw new MarbException(503,"host_state_unavailable","Fresh host status is unavailable.");
        return new(s.ObservedAt,s.Ready,s.Policy.DiskWritable,s.Disk.Available?s.Disk.FreeBytes:null,
            s.Disk.Available?s.Disk.TotalBytes:null,s.Policy.Requested.ToString(),s.Policy.Effective.ToString(),
            s.Policy.GameDetected,s.Policy.DetectionAvailable,s.Policy.BackgroundConcurrency);
    }
    private static async Task<T> HostCallAsync<T>(Func<CancellationToken,ValueTask<T>> action,CancellationToken ct)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try { return await action(deadline.Token).AsTask().WaitAsync(deadline.Token); }
        catch(Exception ex) when(!ct.IsCancellationRequested && ex is IOException or UnauthorizedAccessException
            or InvalidOperationException or TimeoutException or OperationCanceledException or JsonException)
        { throw new MarbException(503,"host_unavailable","Host control is unavailable."); }
    }
    private static async Task<HostPublicStatus> GetAsync(HttpContext http)
    {
        await AuthorizeAsync(http,"host.read");
        return Project(await HostCallAsync(Platform(http).GetStatusAsync,http.RequestAborted));
    }
    private static async Task<IResult> SetAsync(HttpContext http,HostProfileRequest request,IIdempotencyStore replay,
        [Microsoft.AspNetCore.Mvc.FromHeader(Name="Idempotency-Key")] string? idempotencyKey)
    {
        var (principal,scope)=await AuthorizeAsync(http,"host.manage");
        if(!Enum.TryParse<ProfileMode>(request.Profile,false,out var profile) ||
            !Enum.IsDefined(profile)||profile.ToString()!=request.Profile)
            throw new MarbException(400,"invalid_profile","Invalid host profile.");
        var header=http.Request.Headers["Idempotency-Key"];
        if(header.Count!=1 || string.IsNullOrWhiteSpace(idempotencyKey))
            throw new MarbException(400,"idempotency_key_required","One Idempotency-Key is required.");
        var host=Platform(http); // no replay claim for an absent adapter
        var fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile.ToString())));
        var key=new IdempotencyRequest(scope,principal.UserId,"host.manage.profile",idempotencyKey,fingerprint);
        var claim=await replay.BeginAsync(key,TimeSpan.FromMinutes(1),http.RequestAborted);
        if(claim.State==IdempotencyState.Replay && claim.Response is {StatusCode:200,JsonBody:not null} response)
            return Results.Text(response.JsonBody,"application/json",Encoding.UTF8,200);
        if(claim.State!=IdempotencyState.Acquired || claim.Lease is null)
            throw new MarbException(409,claim.State==IdempotencyState.InProgress?"idempotency_in_progress":"idempotency_recovery_required",
                "The original host request must be resolved before retrying.");
        // An IPC timeout or crash may have applied the requested profile. Keep the
        // durable claim and require explicit reconciliation; never blindly retry.
        var current=await HostCallAsync(ct=>host.SetProfileAsync(profile,ct),http.RequestAborted);
        if(current.Policy.Requested!=profile)
            throw new MarbException(503,"host_profile_unconfirmed","The host did not confirm the requested profile.");
        var body=JsonSerializer.Serialize(Project(current),JsonSerializerOptions.Web);
        if(!await replay.CompleteAsync(claim.Lease,new(200,body),http.RequestAborted))
            throw new MarbException(409,"idempotency_lease_lost","Host request requires reconciliation.");
        return Results.Text(body,"application/json",Encoding.UTF8,200);
    }
    private sealed class HostHealth(IServiceProvider services):IProviderHealth
    {
        public string CapabilityId=>"host";
        public async ValueTask<Capability> CheckAsync(CancellationToken ct)
        {
            var platform=services.GetService<IHostPlatform>();
            if(platform is null) return new(CapabilityId,CapabilityState.Unavailable,"host_adapter_missing",null);
            try
            {
                var status=Project(await HostCallAsync(platform.GetStatusAsync,ct));
                return new(CapabilityId,status.Ready?CapabilityState.Available:CapabilityState.Degraded,
                    status.Ready?null:"host_not_ready","1");
            }
            catch(MarbException) { return new(CapabilityId,CapabilityState.Unavailable,"host_probe_failed",null); }
        }
    }
}
#endif
