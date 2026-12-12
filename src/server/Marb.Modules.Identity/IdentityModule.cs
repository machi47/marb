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
        services.AddSingleton<IdentityDb>();
        services.AddSingleton<IdentityService>();
        services.AddScoped<ICurrentPrincipal,BearerPrincipal>();
    }
    public void MapEndpoints(RouteGroupBuilder routes)
    {
        var auth=routes.MapGroup("/auth");
        auth.AddEndpointFilter(async(ctx,next)=>
        {
            SecureResponse(ctx.HttpContext);
            return await next(ctx);
        });
        auth.MapPost("/login",async(LoginRequest body,HttpContext http,IdentityService service,CancellationToken ct)=>
            await service.LoginAsync(body.Username,body.Password,body.DeviceName,http.Connection.RemoteIpAddress,ct)).AllowAnonymous();
        auth.MapPost("/refresh",async(RefreshRequest body,HttpContext http,IdentityService service,CancellationToken ct)=>
            await service.RotateAsync(body.RefreshToken,http.Connection.RemoteIpAddress,ct)).AllowAnonymous();
        auth.MapPost("/invite/redeem",async(InviteRequest body,HttpContext http,IdentityService service,CancellationToken ct)=>
            await service.RedeemInviteAsync(body.Code,body.Username,body.DisplayName,body.Password,http.Connection.RemoteIpAddress,ct)).AllowAnonymous();
        auth.MapPost("/recover",async(RecoveryRequest body,HttpContext http,IdentityService service,CancellationToken ct)=>
            await service.RecoverAsync(body.Username,body.RecoveryCode,body.NewPassword,http.Connection.RemoteIpAddress,ct)).AllowAnonymous();
        auth.MapPost("/password",async(ChangePasswordRequest body,HttpContext http,IdentityService service,ICurrentPrincipal current,CancellationToken ct)=>
            await service.ChangePasswordAsync(await RequireAsync(current,ct),body.OldPassword,body.NewPassword,http.Connection.RemoteIpAddress,ct));
        auth.MapPost("/logout",async(IdentityService service,ICurrentPrincipal current,CancellationToken ct)=>
        { await service.LogoutAsync(await RequireAsync(current,ct),ct);return Results.NoContent(); });
        auth.MapGet("/me",async(IdentityService service,ICurrentPrincipal current,CancellationToken ct)=>
            await service.GetUserAsync(await RequireAsync(current,ct),ct));
        var household=routes.MapGroup("/household");
        household.AddEndpointFilter(async(ctx,next)=>{SecureResponse(ctx.HttpContext);return await next(ctx);});
        household.MapPost("/invites",async(CreateInviteRequest body,IdentityService service,ICurrentPrincipal current,CancellationToken ct)=>
            await service.CreateInviteAsync(await RequireAsync(current,ct),body.Role,ct));
        household.MapGet("/audit",async(long? after,int? limit,IdentityService service,ICurrentPrincipal current,CancellationToken ct)=>
            await service.ReadAuditAsync(await RequireAsync(current,ct),after??0,limit??50,ct));
        var users=routes.MapGroup("/users");
        users.AddEndpointFilter(async(ctx,next)=>{SecureResponse(ctx.HttpContext);return await next(ctx);});
        users.MapGet("",async(IdentityService service,ICurrentPrincipal current,CancellationToken ct)=>
            await service.ListUsersAsync(await RequireAsync(current,ct),ct));
        users.MapPut("/{id:guid}/state",async(Guid id,UserStateRequest body,IdentityService service,ICurrentPrincipal current,CancellationToken ct)=>
            await service.SetUserStateAsync(await RequireAsync(current,ct),id,body.Role,body.Disabled,ct));
    }

    public static async ValueTask<Principal> RequireAsync(ICurrentPrincipal current,CancellationToken ct)=>
        await current.GetAsync(ct)??throw IdentityRules.Invalid();

    // Bearer only, no ambient cookies. Anonymous credential endpoints accept JSON only;
    // cross-site browser requests are additionally refused (no permissive CORS).
    public static void SecureResponse(HttpContext http)
    {
        http.Response.Headers.CacheControl="no-store";
        http.Response.Headers.Pragma="no-cache";
        if(!http.Request.IsHttps)throw new MarbException(400,"https_required","HTTPS is required.");
        if(http.Request.Headers.TryGetValue("Sec-Fetch-Site",out var site)&&site.Any(v=>v=="cross-site"))
            throw IdentityRules.Forbidden();
        if(HttpMethods.IsPost(http.Request.Method)||HttpMethods.IsPut(http.Request.Method))
        {
            if(http.Request.ContentLength>16*1024)throw new MarbException(413,"request_too_large","Request is too large.");
            if(http.Request.Path.Value?.EndsWith("/logout",StringComparison.Ordinal)!=true&&!http.Request.HasJsonContentType())
                throw new MarbException(415,"json_required","JSON is required.");
        }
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
