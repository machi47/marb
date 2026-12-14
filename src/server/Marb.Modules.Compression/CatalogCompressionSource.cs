using Marb.Contracts;
using Marb.Workers.Media;

namespace Marb.Modules.Compression;

/// Provider-owned original reader. The implementation receives a verified canonical asset
/// and a server-internal reference, not a caller-supplied provider ID/path. It must use its own
/// account mapping and the supplied real actor, confirm provider version/hash and paired
/// classification, return the immutable original (not a preview), and own/dispose its response.
public interface ICompressionProviderSource
{
    string Provider { get; }
    Task<SourceSnapshot> OpenOriginalAsync(Principal actor, Asset asset, string providerReference,
        CancellationToken cancellationToken);
}

/// Actual core catalog/resolver + resource authorization adapter. Individual providers keep
/// ownership of payloads; this router never opens provider files or reconstructs storage paths.
public sealed class CatalogCompressionSource : ICompressionSource
{
    private readonly IAssetCatalog catalog;
    private readonly IProviderAssetResolver resolver;
    private readonly IResourceAuthorizer authorizer;
    private readonly IReadOnlyDictionary<string, ICompressionProviderSource> readers;
    private static readonly IReadOnlyDictionary<string, string> SourceOperations =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["immich"] = "photos.download",
            ["nextcloud"] = "files.download",
            ["jellyfin"] = "media.stream",
            ["marb-import"] = "media.read"
        };

    internal static string SourceReadOperation(string provider) =>
        SourceOperations.TryGetValue(provider, out var operation) ? operation :
            throw new MarbException(503, "compression_source_unavailable", "This provider cannot supply a verified original.");

    public CatalogCompressionSource(IAssetCatalog catalog, IProviderAssetResolver resolver,
        IResourceAuthorizer authorizer, IEnumerable<ICompressionProviderSource> readers)
    {
        this.catalog = catalog; this.resolver = resolver; this.authorizer = authorizer;
        var map = new Dictionary<string, ICompressionProviderSource>(StringComparer.Ordinal);
        foreach (var reader in readers)
        {
            if (!SourceOperations.ContainsKey(reader.Provider) || !map.TryAdd(reader.Provider, reader))
                throw new InvalidOperationException("Unknown or duplicate compression source provider.");
        }
        this.readers = map;
    }

    public async Task<SourceSnapshot> OpenAsync(Principal actor, OwnerScope scope, Guid assetId,
        long expectedVersion, CancellationToken ct)
    {
        if (!actor.IsValid || !scope.IsValid || actor.HouseholdId != scope.HouseholdId ||
            assetId == Guid.Empty || expectedVersion < 1 ||
            !await authorizer.AuthorizeAsync(actor, scope, CompressionOperations.Create, assetId, ct))
            throw new MarbException(403, "compression_source_denied", "Compression source is not permitted.");
        var asset = await catalog.GetAsync(scope, assetId, ct);
        if (asset is null || asset.Id != assetId || asset.OwnerScope != scope ||
            asset.Version != expectedVersion || asset.State != "ready" || asset.LogicalSizeBytes <= 0 ||
            !BoundedIo.IsSha256(asset.ContentHash))
            throw new CompressionFailure("source_changed");
        if (!readers.TryGetValue(asset.Provider, out var reader) ||
            !SourceOperations.TryGetValue(asset.Provider, out var operation))
            throw new MarbException(503, "compression_source_unavailable", "This provider cannot supply a verified original.");
        if (!await authorizer.AuthorizeAsync(actor, scope, operation, assetId, ct))
            throw new MarbException(403, "compression_source_denied", "Compression source is not permitted.");
        var reference = await resolver.ResolveAsync(scope, assetId, asset.Provider, ct);
        if (string.IsNullOrWhiteSpace(reference))
            throw new CompressionFailure("source_changed");
        SourceSnapshot snapshot = await reader.OpenOriginalAsync(actor, asset, reference, ct);
        try
        {
            if (!snapshot.Content.CanRead || snapshot.Info.Bytes != asset.LogicalSizeBytes ||
                !BoundedIo.SameHash(snapshot.Info.Sha256, asset.ContentHash!) ||
                !Enum.IsDefined(snapshot.Info.Format))
                throw new CompressionFailure("source_changed");
            // Recheck the catalog and permission after upstream open. CompressionEngine
            // verifies the complete byte stream; the final publication transaction must
            // repeat the version/session check immediately before committing the result.
            var current = await catalog.GetAsync(scope, assetId, ct);
            if (current != asset || !await authorizer.AuthorizeAsync(actor, scope, operation, assetId, ct))
                throw new CompressionFailure("source_changed");
            return snapshot;
        }
        catch
        {
            await snapshot.DisposeAsync();
            throw;
        }
    }
}

/// Bridge for a real shared host policy. Register explicitly with the host-owned
/// CoreWorkloadPolicy.MayContinueAsync method; do not acquire a second permit.
public sealed class CompressionWorkloadSignal(
    Func<string, CancellationToken, ValueTask<bool>> checkpoint) : ICompressionWorkloadSignal
{
    public ValueTask<bool> MayContinueAsync(CancellationToken ct) =>
        checkpoint(CompressionOperations.Workload, ct);
}
