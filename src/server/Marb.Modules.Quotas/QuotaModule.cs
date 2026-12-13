using Marb.Contracts;
using Marb.Core;
using Marb.Modules.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Marb.Modules.Quotas;

public sealed class QuotaModule:IMarbModule
{
    public string Id=>"quotas";
    public void RegisterServices(IServiceCollection services,IConfiguration configuration)
    {
        services.AddSingleton(QuotaLedger.Migration());
        services.AddSingleton(QuotaLedger.ProviderCoverageMigration());
        services.Configure<QuotaOptions>(configuration.GetSection("Marb:Quotas"));
        services.TryAddSingleton<IPhysicalSpaceProbe,HostPhysicalSpaceProbe>();
        services.AddSingleton<QuotaLedger>();
        services.AddSingleton<IQuotaReservations>(s=>s.GetRequiredService<QuotaLedger>());
        services.AddSingleton<IProviderHealth,QuotaHealth>();
    }
    public void MapEndpoints(RouteGroupBuilder routes)
    {
        var q=routes.MapGroup("/quotas");
        q.AddEndpointFilter(async(ctx,next)=>{IdentityModule.SecureResponse(ctx.HttpContext);return await next(ctx);});
        q.MapGet("",async(ICurrentPrincipal current,QuotaLedger ledger,CancellationToken ct)=>
        {
            var p=await IdentityModule.RequireAsync(current,ct);
            return await ledger.GetUsageAsync(new(p.HouseholdId,ScopeKind.PrivateUser,p.UserId),ct);
        });
        q.MapGet("/shared",async(ICurrentPrincipal current,QuotaLedger ledger,CancellationToken ct)=>
        {
            var p=await IdentityModule.RequireAsync(current,ct);
            return await ledger.GetUsageAsync(new(p.HouseholdId,ScopeKind.HouseholdLibrary,p.HouseholdId),ct);
        });
        q.MapGet("/users/{id:guid}",async(Guid id,ICurrentPrincipal current,IdentityService identity,QuotaLedger ledger,CancellationToken ct)=>
        {
            var p=await IdentityModule.RequireAsync(current,ct);
            if(id!=p.UserId&&await identity.CurrentRoleAsync(p,ct)!=IdentityRules.Admin)throw IdentityRules.Forbidden();
            return await ledger.GetUsageAsync(new(p.HouseholdId,ScopeKind.PrivateUser,id),ct);
        });
        q.MapPut("/users/{id:guid}/limit",async(Guid id,HttpContext http,ICurrentPrincipal current,QuotaLedger ledger,CancellationToken ct)=>
        {
            var body=await IdentityModule.ReadBodyAsync<LimitRequest>(http,ct);
            var p=await IdentityModule.RequireAsync(current,ct);
            await ledger.SetLimitAsync(p,new(p.HouseholdId,ScopeKind.PrivateUser,id),body.LimitBytes,ct);
            return Results.NoContent();
        });
        q.MapPut("/shared/limit",async(HttpContext http,ICurrentPrincipal current,QuotaLedger ledger,CancellationToken ct)=>
        {
            var body=await IdentityModule.ReadBodyAsync<LimitRequest>(http,ct);
            var p=await IdentityModule.RequireAsync(current,ct);
            await ledger.SetLimitAsync(p,new(p.HouseholdId,ScopeKind.HouseholdLibrary,p.HouseholdId),body.LimitBytes,ct);
            return Results.NoContent();
        });
    }
    public sealed record LimitRequest(long LimitBytes);
}
public sealed class QuotaHealth(IOptions<QuotaOptions> options,IPhysicalSpaceProbe disk):IProviderHealth
{
    public string CapabilityId=>"quotas";
    public ValueTask<Capability> CheckAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var o=options.Value;
        var available=o.Enabled&&o.MinimumFreeBytes>=0&&o.MaxOutstandingPerScope is >=1 and <=10000&&disk.AvailableBytes() is >=0;
        return ValueTask.FromResult(new Capability(CapabilityId,available?CapabilityState.Degraded:CapabilityState.Unavailable,
            available?"scope_provider_coverage_and_integrated_qualification_required":"physical_volume_unavailable","0.1"));
    }
}
