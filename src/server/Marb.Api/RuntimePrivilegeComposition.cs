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
#if MARB_PHOTOS_MODULE
        if(modules.Any(m=>m is Marb.Modules.Photos.PhotosModule))
            RegisterOwned(services,new RuntimePrivilegeParticipant("photos",
                Marb.Modules.Photos.PhotoDatabasePrivileges.GrantAsync,
                Marb.Modules.Photos.PhotoDatabasePrivileges.VerifyRuntimeAsync));
#endif
#if MARB_COMPRESSION_MODULE
        if(modules.Any(m=>m is Marb.Modules.Compression.CompressionModule))
        {
            // Compression owns and self-registers its privilege participant in
            // its real module. Require it; never silently run with missing grants.
            var expected=new RuntimePrivilegeParticipant("compression",
                Marb.Modules.Compression.CompressionDatabasePrivileges.GrantAsync,
                Marb.Modules.Compression.CompressionDatabasePrivileges.VerifyRuntimeAsync);
            if(!services.Any(d=>d.ImplementationInstance is RuntimePrivilegeParticipant p && p==expected))
                throw new InvalidOperationException("Compression module must register its actual runtime privilege participant.");
        }
#endif
    }

    private static void RegisterOwned(IServiceCollection services,RuntimePrivilegeParticipant participant)
    {
        // Allow the same explicit owner implementation if it self-registers in
        // a later coordinated revision, but never substitute a different verifier.
        var existing=services.Where(d=>d.ImplementationInstance is RuntimePrivilegeParticipant p &&
            p.Id==participant.Id).Select(d=>(RuntimePrivilegeParticipant)d.ImplementationInstance!).ToArray();
        if(existing.Length==0) services.AddSingleton(participant);
        else if(existing.Length!=1||existing[0]!=participant)
            throw new InvalidOperationException("Conflicting module runtime privilege registration.");
    }
}
