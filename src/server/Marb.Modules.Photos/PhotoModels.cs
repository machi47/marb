using Marb.Contracts;
namespace Marb.Modules.Photos;

public sealed record PhotoStart(string Name, string MimeType, long Size, string Sha256,
    DateTimeOffset CapturedAt, DateTimeOffset ModifiedAt);
public sealed record UploadState(Guid Id, long Offset, long Size, bool Verified, Guid? AssetId, string Sha256, bool Cancelled = false);
public sealed record PhotoItem(Guid Id, string Name, string MimeType, long Size, string Sha256,
    DateTimeOffset CapturedAt, DateTimeOffset ModifiedAt, bool Favorite, Guid? MotionVideoAssetId = null);
public sealed record PhotoAlbum(Guid Id, string Name, IReadOnlyList<Guid> AssetIds);
public sealed record AlbumInput(string Name, Guid[] AssetIds);
public sealed record FavoriteInput(bool Favorite);
public sealed record MotionInput(Guid VideoAssetId);

public sealed class PhotoOptions
{
    public string? StagingRoot { get; init; }
    public string? ImmichOrigin { get; init; }
    public long MaxAssetBytes { get; init; } = 10L * 1024 * 1024 * 1024;
    public int MaxChunkBytes { get; init; } = 4 * 1024 * 1024;
}
internal sealed record PhotoMapping(Guid ProviderUserId,string ApiKey)
{
    public override string ToString() => "[REDACTED photo account]";
}
internal interface IPhotoAccountResolver
{
    Task<PhotoMapping> ResolveAsync(OwnerScope scope,string operation,Guid? assetId,CancellationToken ct);
}

// Explicit actor from an admitted shared job. Never manufacture a current HTTP principal.
internal interface IPhotoActorAccountResolver
{
    Task<PhotoMapping> ResolveForActorAsync(Principal actor,OwnerScope scope,string operation,Guid assetId,CancellationToken ct);
}

internal sealed record Transfer(Guid Id, PhotoStart Input, Guid ProviderUserId, DateTimeOffset Created,
    long Offset = 0, Guid? OriginalReservation = null, Guid? TemporaryReservation = null,
    Guid? ProviderId = null, Guid? CatalogId = null, bool Charged = false, bool Verified = false,
    bool Favorite = false, bool TemporaryReleased = false, bool ProviderAttempted = false,
    bool Cancelled = false, bool OriginalReleased = false, DateTimeOffset? LeaseExpiresAt = null,
    Guid? MotionIntentAssetId = null, Guid? MotionVideoAssetId = null,
    bool OriginalReservationAttempted = false, bool TemporaryReservationAttempted = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public UploadState Public => new(Id, Offset, Input.Size, Verified, Verified ? CatalogId : null, Input.Sha256, Cancelled);
    [System.Text.Json.Serialization.JsonIgnore]
    public bool MayAbort => !Verified && !ProviderAttempted && !ProviderId.HasValue && !Charged && !CatalogId.HasValue;
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset Expiry => LeaseExpiresAt ?? Created.AddHours(24);
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CleanupPending => Verified ? !TemporaryReleased : !Cancelled ||
        ((OriginalReservationAttempted || OriginalReservation.HasValue) && !OriginalReleased) ||
        ((TemporaryReservationAttempted || TemporaryReservation.HasValue) && !TemporaryReleased);
    [System.Text.Json.Serialization.JsonIgnore]
    public PhotoItem Item => new(CatalogId!.Value, Input.Name, Input.MimeType, Input.Size,
        Input.Sha256, Input.CapturedAt, Input.ModifiedAt, Favorite, MotionVideoAssetId);
}
internal sealed record StartReceipt(Guid UploadId, PhotoStart Input);
internal static class PhotoErrors
{
    public static MarbException Invalid(string detail) => new(400, "photo_invalid", detail);
    public static MarbException Missing() => new(404, "photo_not_found", "Photo resource not found.");
    public static MarbException Conflict(string detail) => new(409, "photo_conflict", detail);
    public static MarbException Unavailable(string detail = "Photo service is unavailable.") => new(503, "photo_unavailable", detail);
}
