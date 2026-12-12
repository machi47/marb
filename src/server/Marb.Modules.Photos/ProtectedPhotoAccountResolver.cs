using Marb.Contracts;
using Marb.Modules.Authorization;
using Microsoft.Extensions.DependencyInjection;
namespace Marb.Modules.Photos;

// Lane 08 owns encrypted provider bindings, uniqueness, revocation and authorization.
// No configuration/API-key fallback: missing cipher or mapping must fail closed.
internal sealed class ProtectedPhotoAccountResolver(ICurrentPrincipal current,IServiceProvider services) : IPhotoAccountResolver
{
    public async Task<PhotoMapping> ResolveAsync(OwnerScope scope,string operation,Guid? assetId,CancellationToken ct)
    {
        var principal = await current.GetAsync(ct);
        if (principal is null || !principal.IsValid)
            throw new MarbException(401,"unauthenticated","A valid Marb session is required.");
        var store = services.GetService<ProviderCredentialStore>() ??
            throw PhotoErrors.Unavailable("Protected photo account provisioning is unavailable.");
        var binding = await store.ResolveAsync(principal,scope,"immich",operation,assetId,ct);
        if (binding.Provider != "immich" || !Guid.TryParse(binding.AccountReference,out var account) ||
            account == Guid.Empty || string.IsNullOrWhiteSpace(binding.Secret) ||
            binding.Secret.Any(char.IsControl))
            throw PhotoErrors.Unavailable("Invalid protected photo account mapping.");
        return new(account,binding.Secret);
    }
}
