using Marb.Core;
using Marb.Persistence;

/// The real identity owner already supplies the restricted-role verifier. Use
/// it when the actual security trio is selected; explicit test-only compositions
/// must not accidentally assume real security migrations were installed.
internal static class RuntimePrivilegeComposition
{
    public static void Register(IServiceCollection services,IReadOnlyList<IMarbModule> modules)
    {
        services.AddSingleton(new RuntimePrivilegeParticipant("core",
            CoreDatabasePrivileges.GrantAsync,CoreDatabasePrivileges.VerifyRuntimeAsync));
#if MARB_SECURITY_MODULES
        bool identity=modules.Any(m=>m is Marb.Modules.Identity.IdentityModule);
        bool authorization=modules.Any(m=>m is Marb.Modules.Authorization.AuthorizationModule);
        bool quota=modules.Any(m=>m is Marb.Modules.Quotas.QuotaModule);
        if((identity||authorization||quota)&&!(identity&&authorization&&quota))
            throw new InvalidOperationException("The real security modules must be composed together.");
        if(identity) services.AddSingleton(new RuntimePrivilegeParticipant("identity",
            Marb.Modules.Identity.SecurityDatabasePrivileges.GrantAsync,
            Marb.Modules.Identity.SecurityDatabasePrivileges.VerifyRuntimeAsync));
#endif
    }
}
