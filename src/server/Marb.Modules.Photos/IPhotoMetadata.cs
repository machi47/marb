using Marb.Contracts;
namespace Marb.Modules.Photos;

// All methods are scoped to a canonical private user, with no public provider identifiers.
// Mutation callers hold the gateway's scope gate; database unique constraints provide a second fence.
internal interface IPhotoMetadata
{
    Task BindRootAsync(Guid rootId,bool mayInitialize,CancellationToken ct);
    Task<Transfer?> GetAsync(OwnerScope scope,Guid id,CancellationToken ct);
    Task<Transfer?> ByHashAsync(OwnerScope scope,string hash,CancellationToken ct);
    Task<Transfer?> ByAssetAsync(OwnerScope scope,Guid assetId,CancellationToken ct);
    Task SaveAsync(OwnerScope scope,Transfer transfer,CancellationToken ct);
    Task<StartReceipt?> GetReceiptAsync(OwnerScope scope,Guid key,CancellationToken ct);
    Task SaveReceiptAsync(OwnerScope scope,Guid key,StartReceipt receipt,CancellationToken ct);
    Task<IReadOnlyList<PhotoItem>> ListAsync(OwnerScope scope,long ticks,Guid after,int limit,string? query,bool? favorite,Guid[]? membership,CancellationToken ct);
    Task<PhotoAlbum?> GetAlbumAsync(OwnerScope scope,Guid id,CancellationToken ct);
    Task SaveAlbumAsync(OwnerScope scope,PhotoAlbum album,CancellationToken ct);
    Task<PhotoAlbum[]> AlbumsAsync(OwnerScope scope,CancellationToken ct);
    Task<IReadOnlyList<CleanupCandidate>> CleanupCandidatesAsync(DateTimeOffset now,int limit,CancellationToken ct);
    Task DeferCleanupAsync(OwnerScope scope,Guid id,DateTimeOffset retryAt,CancellationToken ct);
}
internal sealed record CleanupCandidate(OwnerScope Scope,Guid Id);
