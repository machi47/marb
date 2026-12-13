using Marb.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Marb.Core;

/// Explicit composition only. Feature routes are relative to the /api/v1 group.
/// Modules must call IResourceAuthorizer for resource access after the identity gate.
/// AllowAnonymous is reserved for reviewed identity bootstrap/login or pairing endpoints.
public interface IMarbModule
{
    string Id { get; }
    void RegisterServices(IServiceCollection services, IConfiguration configuration);
    void MapEndpoints(RouteGroupBuilder routes);
}

public sealed class MarbApiRouteMetadata { }
public static class ModuleComposition
{
    private static readonly object IdentityChecked = new();
    public static void RegisterMarbModules(this IServiceCollection services,
        IConfiguration configuration, IReadOnlyList<IMarbModule> modules)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var module in modules)
        {
            if (string.IsNullOrWhiteSpace(module.Id) || !ids.Add(module.Id))
                throw new InvalidOperationException("Invalid or duplicate module ID.");
            module.RegisterServices(services, configuration);
        }
        services.TryAddScoped<ICurrentPrincipal, UnavailablePrincipal>();
        services.TryAddScoped<IResourceAuthorizer, DenyResourceAuthorizer>();
    }
    public static RouteGroupBuilder MapMarbApi(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1").WithMetadata(new MarbApiRouteMetadata());
        group.AddEndpointFilter(async (context, next) =>
        {
            await CheckIdentityAsync(context.HttpContext);
            return await next(context);
        });
        return group;
    }
    /// Invoked by gateway middleware after routing but BEFORE model binding.
    /// Endpoint filter repeats this check when an alternate host omitted the middleware.
    public static async ValueTask CheckIdentityAsync(HttpContext http)
    {
        if(http.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null ||
            http.Items.ContainsKey(IdentityChecked)) return;
        var identity=http.RequestServices.GetRequiredService<ICurrentPrincipal>();
        var principal=await identity.GetAsync(http.RequestAborted);
        if(principal is null || !principal.IsValid)
            throw new MarbException(401,"unauthenticated","A valid Marb session is required.");
        http.Items[IdentityChecked]=true;
    }
    public static async ValueTask<Principal> RequireScopeAsync(HttpContext http, OwnerScope scope,
        string operation, Guid? resourceId = null)
    {
        var principal = await http.RequestServices.GetRequiredService<ICurrentPrincipal>()
            .GetAsync(http.RequestAborted);
        if (principal is null || !principal.IsValid)
            throw new MarbException(401, "unauthenticated", "A valid Marb session is required.");
        if (!scope.IsValid || principal.HouseholdId != scope.HouseholdId ||
            !await http.RequestServices.GetRequiredService<IResourceAuthorizer>()
                .AuthorizeAsync(principal, scope, operation, resourceId, http.RequestAborted))
            throw new MarbException(403, "forbidden", "Access is not permitted.");
        return principal;
    }
}
public sealed class UnavailablePrincipal : ICurrentPrincipal
{
    public ValueTask<Principal?> GetAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult<Principal?>(null);
}
public sealed class DenyResourceAuthorizer : IResourceAuthorizer
{
    public ValueTask<bool> AuthorizeAsync(Principal principal, OwnerScope scope, string operation,
        Guid? resourceId, CancellationToken cancellationToken) => ValueTask.FromResult(false);
}
