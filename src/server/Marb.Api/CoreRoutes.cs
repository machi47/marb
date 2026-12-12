using Marb.Contracts;
using Marb.Core;
using Marb.Persistence;
using Npgsql;

public sealed record StorageSummary(OwnerScope Scope,CatalogUsage Catalog,StorageUsage? Quota,bool EnforcementAvailable);

public static class CoreRoutes
{
    private static async ValueTask<OwnerScope> ScopeAsync(HttpContext http,string? scopeKind,Guid? scopeId,
        string operation,Guid? resourceId=null)
    {
        var principal=await http.RequestServices.GetRequiredService<ICurrentPrincipal>().GetAsync(http.RequestAborted);
        if(principal is null || !principal.IsValid)
            throw new MarbException(401,"unauthenticated","A valid Marb session is required.");
        var kind=ScopeKind.PrivateUser;
        if(scopeKind is not null && (!Enum.TryParse(scopeKind,false,out kind) ||
            !Enum.IsDefined(kind) || kind.ToString()!=scopeKind))
            throw new MarbException(400,"invalid_scope","Invalid scope kind.");
        var id=scopeId??(kind switch {ScopeKind.PrivateUser=>principal.UserId,
            ScopeKind.HouseholdLibrary=>principal.HouseholdId,_=>Guid.Empty});
        var scope=new OwnerScope(principal.HouseholdId,kind,id);
        await ModuleComposition.RequireScopeAsync(http,scope,operation,resourceId);
        return scope;
    }
    private static int Limit(int? limit)
    {
        var result=limit??50;
        if(result is < 1 or > 100) throw new MarbException(400,"invalid_limit","Limit must be between 1 and 100.");
        return result;
    }
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/server",async (NpgsqlDataSource db,IConfiguration config,CapabilityService caps,CancellationToken ct) =>
        {
            await using var cmd=db.CreateCommand("SELECT id FROM marb_core.server_identity WHERE singleton=true");
            if(await cmd.ExecuteScalarAsync(ct) is not Guid id)
                throw new MarbException(503,"core_not_ready","Server identity is unavailable.");
            return TypedResults.Ok(new Server(id,config["Marb:DisplayName"]??"Marb","v1",await caps.GetAsync(ct)));
        }).WithName("GetServer").Produces<Problem>(401,"application/problem+json").Produces<Problem>(503,"application/problem+json");
        api.MapGet("/capabilities",async (CapabilityService caps,CancellationToken ct) =>
            TypedResults.Ok(await caps.GetAsync(ct)))
            .WithName("GetCapabilities").Produces<Problem>(401,"application/problem+json").Produces<Problem>(503,"application/problem+json");
        api.MapGet("/jobs",async (HttpContext http,IJobQueue queue,string? scopeKind,Guid? scopeId,string? cursor,int? limit) =>
        {
            var scope=await ScopeAsync(http,scopeKind,scopeId,"jobs.read");
            return TypedResults.Ok(await queue.ListAsync(scope,cursor,Limit(limit),http.RequestAborted));
        }).WithName("ListJobs").Produces<Problem>(400,"application/problem+json").Produces<Problem>(401,"application/problem+json").Produces<Problem>(403,"application/problem+json").Produces<Problem>(503,"application/problem+json");
        api.MapGet("/jobs/{id:guid}",async (Guid id,HttpContext http,IJobQueue queue,string? scopeKind,Guid? scopeId) =>
        {
            var scope=await ScopeAsync(http,scopeKind,scopeId,"jobs.read",id);
            return TypedResults.Ok(await queue.GetAsync(scope,id,http.RequestAborted)
                ??throw new MarbException(404,"not_found","Job not found."));
        }).WithName("GetJob").Produces<Problem>(401,"application/problem+json").Produces<Problem>(403,"application/problem+json").Produces<Problem>(404,"application/problem+json").Produces<Problem>(503,"application/problem+json");
        api.MapPost("/jobs/{id:guid}/cancel",async (Guid id,HttpContext http,PostgresJobQueue queue,string? scopeKind,Guid? scopeId,
            [Microsoft.AspNetCore.Mvc.FromHeader(Name="Idempotency-Key")] string? idempotencyKey) =>
        {
            var scope=await ScopeAsync(http,scopeKind,scopeId,"jobs.cancel",id);
            if(string.IsNullOrWhiteSpace(idempotencyKey) || http.Request.Headers["Idempotency-Key"].Count!=1)
                throw new MarbException(400,"idempotency_key_required","One Idempotency-Key is required.");
            var actor=await http.RequestServices.GetRequiredService<ICurrentPrincipal>().GetAsync(http.RequestAborted);
            if(actor is null || !actor.IsValid || actor.HouseholdId!=scope.HouseholdId)
                throw new MarbException(401,"unauthenticated","A valid Marb session is required.");
            return TypedResults.Ok(await queue.CancelIdempotentlyAsync(scope,id,actor.UserId,idempotencyKey,http.RequestAborted));
        }).WithName("CancelJob").Produces<Problem>(400,"application/problem+json").Produces<Problem>(401,"application/problem+json").Produces<Problem>(403,"application/problem+json")
            .Produces<Problem>(404,"application/problem+json").Produces<Problem>(409,"application/problem+json").Produces<Problem>(503,"application/problem+json");
        api.MapGet("/storage",async (HttpContext http,IAssetCatalog catalog,string? scopeKind,Guid? scopeId) =>
        {
            var scope=await ScopeAsync(http,scopeKind,scopeId,"storage.read");
            var quota=http.RequestServices.GetService<IQuotaReservations>();
            var usage=quota is null?null:await quota.GetUsageAsync(scope,http.RequestAborted);
            if(usage is not null && usage.Scope!=scope)
                throw new MarbException(503,"quota_scope_mismatch","Quota information is unavailable.");
            return TypedResults.Ok(new StorageSummary(scope,await catalog.GetUsageAsync(scope,http.RequestAborted),
                usage,usage?.EnforcementAvailable??false));
        }).WithName("GetStorage").Produces<Problem>(401,"application/problem+json").Produces<Problem>(403,"application/problem+json").Produces<Problem>(503,"application/problem+json");
        api.MapGet("/storage/assets",async (HttpContext http,IAssetCatalog catalog,string? scopeKind,Guid? scopeId,string? cursor,int? limit) =>
        {
            var scope=await ScopeAsync(http,scopeKind,scopeId,"storage.read");
            return TypedResults.Ok(await catalog.ListAsync(scope,cursor,Limit(limit),http.RequestAborted));
        }).WithName("ListAssets").Produces<Problem>(400,"application/problem+json").Produces<Problem>(401,"application/problem+json").Produces<Problem>(403,"application/problem+json").Produces<Problem>(503,"application/problem+json");
        api.MapGet("/storage/assets/{id:guid}",async (Guid id,HttpContext http,IAssetCatalog catalog,string? scopeKind,Guid? scopeId) =>
        {
            var scope=await ScopeAsync(http,scopeKind,scopeId,"storage.read",id);
            return TypedResults.Ok(await catalog.GetAsync(scope,id,http.RequestAborted)
                ??throw new MarbException(404,"not_found","Asset not found."));
        }).WithName("GetAsset").Produces<Problem>(401,"application/problem+json").Produces<Problem>(403,"application/problem+json").Produces<Problem>(404,"application/problem+json").Produces<Problem>(503,"application/problem+json");
    }
}
