using Marb.Contracts;
using Marb.Core;
using Marb.Modules.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Marb.Modules.Authorization;

public sealed class AuthorizationModule:IMarbModule
{
    public string Id=>"authorization";
    public void RegisterServices(IServiceCollection services,IConfiguration configuration)
    {
        services.AddSingleton(ResourceAuthorization.Migration());
        services.AddSingleton(ProviderCredentialStore.OwnershipMigration());
        services.AddSingleton(ProviderCredentialStore.CanonicalAccountMigration());
        ProtectedKeyRing.Register(services,configuration);
        services.AddScoped<ResourceAuthorization>();
        services.AddScoped<IResourceAuthorizer>(s=>s.GetRequiredService<ResourceAuthorization>());
        services.AddScoped<ProviderCredentialStore>();
    }
    public void MapEndpoints(RouteGroupBuilder routes)
    {
        var shares=routes.MapGroup("/shares");
        shares.AddEndpointFilter(async(ctx,next)=>{IdentityModule.SecureResponse(ctx.HttpContext);return await next(ctx);});
        shares.MapGet("",async(ICurrentPrincipal current,ResourceAuthorization auth,CancellationToken ct)=>
            await auth.ListGrantsAsync(await IdentityModule.RequireAsync(current,ct),ct));
        shares.MapPost("",async(HttpContext http,ICurrentPrincipal current,ResourceAuthorization auth,CancellationToken ct)=>
        {
            var request=await IdentityModule.ReadBodyAsync<GrantRequest>(http,ct);
            var key=http.Request.Headers["Idempotency-Key"];
            if(key.Count!=1||!Guid.TryParse(key[0],out var id))throw IdentityRules.Bad();
            if(request.LifetimeMinutes is <1 or >43200)throw IdentityRules.Bad();
            return await auth.CreateGrantAsync(await IdentityModule.RequireAsync(current,ct),request.ResourceId,
                request.GranteeId,request.Operation,TimeSpan.FromMinutes(request.LifetimeMinutes),id,ct);
        });
        shares.MapDelete("/{id:guid}",async(Guid id,ICurrentPrincipal current,ResourceAuthorization auth,CancellationToken ct)=>
        {
            await auth.RevokeGrantAsync(await IdentityModule.RequireAsync(current,ct),id,ct);
            return Results.NoContent();
        });
    }
    public sealed record GrantRequest(Guid ResourceId,Guid GranteeId,string Operation,int LifetimeMinutes);
}
