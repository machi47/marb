using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marb.Contracts;
using Marb.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Marb.Modules.Identity;

public sealed class BearerPrincipal(IHttpContextAccessor accessor, IdentityService identity):ICurrentPrincipal
{
    public ValueTask<Principal?> GetAsync(CancellationToken ct)
    {
        var request=accessor.HttpContext?.Request;
        if(request is null||!request.IsHttps||!request.Headers.TryGetValue("Authorization",out var values)||values.Count!=1)
            return ValueTask.FromResult<Principal?>(null);
        var value=values[0];
        if(value is null||!value.StartsWith("Bearer ",StringComparison.OrdinalIgnoreCase)||value.Length!=71)
            return ValueTask.FromResult<Principal?>(null);
        return identity.AuthenticateAsync(value[7..],ct);
    }
}
public sealed class IdentityModule:IMarbModule
{
    public string Id=>"identity";
    public void RegisterServices(IServiceCollection services,IConfiguration configuration)
    {
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.AddHttpContextAccessor();
        services.AddSingleton(IdentityDb.Migration());
        services.AddSingleton<IdentityDb>();
        services.AddSingleton<IdentityService>();
        services.AddScoped<ICurrentPrincipal,BearerPrincipal>();
        services.AddSingleton<IProviderHealth,IdentityHealth>();
    }
    public void MapEndpoints(RouteGroupBuilder routes)
    {
        var auth=routes.MapGroup("/auth");
        auth.AddEndpointFilter(async(ctx,next)=>{SecureResponse(ctx.HttpContext);return await next(ctx);});
        auth.MapPost("/login",async(HttpContext http,IdentityService service,CancellationToken ct)=>
        {
            var body=await ReadBodyAsync<LoginRequest>(http,ct);
            return await service.LoginAsync(body.Username,body.Password,body.DeviceName,http.Connection.RemoteIpAddress,ct);
        }).AllowAnonymous().Accepts<LoginRequest>("application/json");
        auth.MapPost("/refresh",async(HttpContext http,IdentityService service,CancellationToken ct)=>
        {
            var body=await ReadBodyAsync<RefreshRequest>(http,ct);
            return await service.RotateAsync(body.RefreshToken,http.Connection.RemoteIpAddress,ct);
        }).AllowAnonymous().Accepts<RefreshRequest>("application/json");
        auth.MapPost("/invite/redeem",async(HttpContext http,IdentityService service,CancellationToken ct)=>
        {
            var body=await ReadBodyAsync<InviteRequest>(http,ct);
            return await service.RedeemInviteAsync(body.Code,body.Username,body.DisplayName,body.Password,http.Connection.RemoteIpAddress,ct);
        }).AllowAnonymous().Accepts<InviteRequest>("application/json");
        auth.MapPost("/recover",async(HttpContext http,IdentityService service,CancellationToken ct)=>
        {
            var body=await ReadBodyAsync<RecoveryRequest>(http,ct);
            return await service.RecoverAsync(body.Username,body.RecoveryCode,body.NewPassword,http.Connection.RemoteIpAddress,ct);
        }).AllowAnonymous().Accepts<RecoveryRequest>("application/json");
        auth.MapPost("/password",async(HttpContext http,IdentityService service,ICurrentPrincipal current,CancellationToken ct)=>
        {
            var body=await ReadBodyAsync<ChangePasswordRequest>(http,ct);
            return await service.ChangePasswordAsync(await RequireAsync(current,ct),body.OldPassword,body.NewPassword,http.Connection.RemoteIpAddress,ct);
        }).Accepts<ChangePasswordRequest>("application/json");
        auth.MapPost("/logout",async(IdentityService service,ICurrentPrincipal current,CancellationToken ct)=>
        {await service.LogoutAsync(await RequireAsync(current,ct),ct);return Results.NoContent();});
        auth.MapGet("/me",async(IdentityService service,ICurrentPrincipal current,CancellationToken ct)=>
            await service.GetUserAsync(await RequireAsync(current,ct),ct));
        var household=routes.MapGroup("/household");
        household.AddEndpointFilter(async(ctx,next)=>{SecureResponse(ctx.HttpContext);return await next(ctx);});
        household.MapPost("/invites",async(HttpContext http,IdentityService service,ICurrentPrincipal current,CancellationToken ct)=>
        {
            var body=await ReadBodyAsync<CreateInviteRequest>(http,ct);
            var key=http.Request.Headers["Idempotency-Key"];
            if(key.Count!=1||!Guid.TryParse(key[0],out var id))throw IdentityRules.Bad();
            return await service.CreateInviteAsync(await RequireAsync(current,ct),body.Role,id,ct);
        }).Accepts<CreateInviteRequest>("application/json");
        household.MapGet("/invites",async(IdentityService service,ICurrentPrincipal current,CancellationToken ct)=>
            await service.ListInvitesAsync(await RequireAsync(current,ct),ct));
        household.MapDelete("/invites/{id:guid}",async(Guid id,IdentityService service,ICurrentPrincipal current,CancellationToken ct)=>
        {await service.RevokeInviteAsync(await RequireAsync(current,ct),id,ct);return Results.NoContent();});
        household.MapGet("/audit",async(long? after,int? limit,IdentityService service,ICurrentPrincipal current,CancellationToken ct)=>
            await service.ReadAuditAsync(await RequireAsync(current,ct),after??0,limit??50,ct));
        var users=routes.MapGroup("/users");
        users.AddEndpointFilter(async(ctx,next)=>{SecureResponse(ctx.HttpContext);return await next(ctx);});
        users.MapGet("",async(IdentityService service,ICurrentPrincipal current,CancellationToken ct)=>
            await service.ListUsersAsync(await RequireAsync(current,ct),ct));
        users.MapPut("/{id:guid}/state",async(Guid id,HttpContext http,IdentityService service,ICurrentPrincipal current,CancellationToken ct)=>
        {
            var body=await ReadBodyAsync<UserStateRequest>(http,ct);
            return await service.SetUserStateAsync(await RequireAsync(current,ct),id,body.Role,body.Disabled,ct);
        }).Accepts<UserStateRequest>("application/json");
    }
    public static async ValueTask<Principal> RequireAsync(ICurrentPrincipal current,CancellationToken ct)=>
        await current.GetAsync(ct)??throw IdentityRules.Invalid();

    // Bearer only, no ambient cookies. Cross-site browser requests are refused.
    public static void SecureResponse(HttpContext http)
    {
        http.Response.Headers.CacheControl="no-store";
        http.Response.Headers.Pragma="no-cache";
        if(!http.Request.IsHttps)throw new MarbException(400,"https_required","HTTPS is required.");
        if(http.Request.Headers.TryGetValue("Sec-Fetch-Site",out var site)&&site.Any(v=>v=="cross-site"))
            throw IdentityRules.Forbidden();
    }
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        MaxDepth=8,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters=true,RespectNullableAnnotations=true
    };
    /// Manual bounded, cancellable credential-body read before JSON deserialization.
    /// Content-Length is not trusted; chunked input is subject to the same cap.
    public static async Task<T> ReadBodyAsync<T>(HttpContext http,CancellationToken ct) where T:class
    {
        const int limit=16*1024;
        SecureResponse(http);
        if(!http.Request.HasJsonContentType())throw new MarbException(415,"json_required","JSON is required.");
        if(http.Request.ContentLength>limit)throw new MarbException(413,"request_too_large","Request is too large.");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var bytes=new byte[limit+1];var count=0;
        try
        {
            while(count<bytes.Length)
            {
                var n=await http.Request.Body.ReadAsync(bytes.AsMemory(count),deadline.Token);
                if(n==0)break;
                count+=n;
            }
            if(count>limit)throw new MarbException(413,"request_too_large","Request is too large.");
            return JsonSerializer.Deserialize<T>(bytes.AsSpan(0,count),Json)??throw new JsonException();
        }
        catch(JsonException){throw new MarbException(400,"invalid_json","Invalid JSON request.");}
        catch(OperationCanceledException) when(!ct.IsCancellationRequested)
        {throw new MarbException(408,"body_timeout","Request body timed out.");}
        finally{CryptographicOperations.ZeroMemory(bytes);}
    }
    public sealed record LoginRequest(string Username,string Password,string DeviceName)
    {public override string ToString()=>"[REDACTED login]";}
    public sealed record RefreshRequest(string RefreshToken)
    {public override string ToString()=>"[REDACTED refresh]";}
    public sealed record InviteRequest(string Code,string Username,string DisplayName,string Password)
    {public override string ToString()=>"[REDACTED invite]";}
    public sealed record RecoveryRequest(string Username,string RecoveryCode,string NewPassword)
    {public override string ToString()=>"[REDACTED recovery]";}
    public sealed record ChangePasswordRequest(string OldPassword,string NewPassword)
    {public override string ToString()=>"[REDACTED password]";}
    public sealed record CreateInviteRequest(string Role);
    public sealed record UserStateRequest(string Role,bool Disabled);
}
public sealed class IdentityHealth(IdentityDb db):IProviderHealth
{
    public string CapabilityId=>"identity";
    public async ValueTask<Capability> CheckAsync(CancellationToken ct)
    {
        await using var c=await db.OpenAsync(ct);
        await using var cmd=IdentityDb.Command(c,null,"SELECT EXISTS(SELECT 1 FROM marb_identity.household)");
        var exists=(bool)(await cmd.ExecuteScalarAsync(ct))!;
        return new(CapabilityId,exists?CapabilityState.Degraded:CapabilityState.Unavailable,
            exists?"local_password_identity_pending_integrated_qualification":"host_bootstrap_required","0.1");
    }
}
