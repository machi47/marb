using Marb.Contracts;
using Microsoft.Extensions.DependencyInjection;
#if MARB_MEDIA_AUTHORIZATION
using Marb.Modules.Authorization;
#endif

namespace Marb.Modules.Media;

// An internal dependency adapter, not a competing identity provider. No
// configuration-secret fallback or dynamic assembly loading. The real lane 08
// adapter is compiled automatically when the project is present in the checkout.
internal sealed record MediaCredential(string AccountReference, string Secret)
{
    public override string ToString() => "[REDACTED media credential]";
}
internal interface IMediaCredentialResolver
{
    bool IsConfigured { get; }
    Task<MediaCredential> ResolveAsync(Principal principal, CancellationToken ct);
}
internal sealed class MediaCredentialResolver(IServiceProvider services) : IMediaCredentialResolver
{
#if MARB_MEDIA_AUTHORIZATION
    public bool IsConfigured => services.GetService<ProviderCredentialStore>() is not null &&
        services.GetService<IProviderCredentialCipher>() is not null;

    public async Task<MediaCredential> ResolveAsync(Principal principal, CancellationToken ct)
    {
        var store = services.GetService<ProviderCredentialStore>() ?? throw Missing();
        var scope = new OwnerScope(principal.HouseholdId, ScopeKind.PrivateUser, principal.UserId);
        var c = await store.ResolveAsync(principal, scope, "jellyfin", "media.read", null, ct);
        return new(c.AccountReference, c.Secret);
    }
#else
    public bool IsConfigured => false;
    public Task<MediaCredential> ResolveAsync(Principal principal, CancellationToken ct) =>
        Task.FromException<MediaCredential>(Missing());
#endif
    private static MarbException Missing() =>
        new(503, "media_identity_unavailable", "The encrypted media identity adapter is unavailable.");
}
