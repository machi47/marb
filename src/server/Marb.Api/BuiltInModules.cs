using Marb.Core;
using Marb.Persistence;

/// Explicit compile-time assembly seam. On the isolated lane, absent security projects
/// produce a diagnostic gateway that denies protected operations. In the integrated tree,
/// use lane 08's actual modules; lane 12 validates/extends this list and deployment.
public static class BuiltInModules
{
    public static IReadOnlyList<IMarbModule> Create()
    {
#if MARB_SECURITY_MODULES
        return [new Marb.Modules.Identity.IdentityModule(),
            new Marb.Modules.Authorization.AuthorizationModule(),
            new Marb.Modules.Quotas.QuotaModule()];
#else
        return Array.Empty<IMarbModule>();
#endif
    }
    public static void RegisterMigrations(IServiceCollection services)
    {
#if MARB_SECURITY_MODULES
        // Exact lane 08 migration APIs (827708915f656611929d58ef8a1151590954dcdb).
        // Runner deduplicates identical migration registrations but rejects divergent SQL.
        services.AddSingleton(Marb.Modules.Identity.IdentityDb.Migration());
        services.AddSingleton(Marb.Modules.Authorization.ResourceAuthorization.Migration());
        services.AddSingleton(Marb.Modules.Quotas.QuotaLedger.Migration());
#endif
    }
}
