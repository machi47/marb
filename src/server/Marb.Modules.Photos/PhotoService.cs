using System.Net.Http.Headers;
using Marb.Contracts;
namespace Marb.Modules.Photos;

internal sealed class PhotoService(PhotoOptions options, PhotoJournal journal, ImmichClient immich,
    IQuotaReservations quotas, IAssetCatalog catalog, IProviderAssetResolver resolver)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private PhotoStart Validate(PhotoStart input)
    {
        if (input.Name is null || input.Name.Length is < 1 or > 255 || input.Name is "." or ".." ||
            input.Name.Any(c => char.IsControl(c) || c is '/' or '\\' or '"' ) ||
            input.MimeType is null || !MediaTypeHeaderValue.TryParse(input.MimeType,out var mime) ||
            mime.Parameters.Count != 0 || !(mime.MediaType!.StartsWith("image/",StringComparison.OrdinalIgnoreCase) ||
            mime.MediaType.StartsWith("video/",StringComparison.OrdinalIgnoreCase)) ||
            mime.MediaType.Equals("image/svg+xml",StringComparison.OrdinalIgnoreCase) ||
            input.Size <= 0 || input.Sha256 is null || input.Sha256.Length != 64 ||
            !input.Sha256.All(Uri.IsHexDigit) || input.CapturedAt == default || input.ModifiedAt == default)
            throw PhotoErrors.Invalid("Invalid original metadata.");
        if (input.Size > options.MaxAssetBytes || options.MaxAssetBytes <= 0)
            throw new MarbException(413,"photo_size_limit","Original exceeds configured size limit.");
        return input with { Sha256 = input.Sha256.ToLowerInvariant(), MimeType = mime.MediaType.ToLowerInvariant(),
            CapturedAt = input.CapturedAt.ToUniversalTime(), ModifiedAt = input.ModifiedAt.ToUniversalTime() };
    }
    private static Task<Transfer?> LoadAsync(string dir,Guid id,CancellationToken ct) =>
        PhotoJournal.ReadAsync<Transfer>(PhotoJournal.TransferPath(dir,id),ct);
    private static async Task<Transfer> RequireAsync(string dir,Guid id,CancellationToken ct) =>
        await LoadAsync(dir,id,ct) ?? throw PhotoErrors.Missing();
    private async Task<Transfer> AssetAsync(OwnerScope scope,string dir,Guid id,CancellationToken ct)
    {
        var canonical = await catalog.GetAsync(scope,id,ct);
        if (canonical is null || canonical.OwnerScope != scope || canonical.Provider != "immich")
            throw PhotoErrors.Missing();
        var provider = await resolver.ResolveAsync(scope,id,"immich",ct);
        await foreach (var t in PhotoJournal.Transfers(dir,ct))
        {
            if (!t.Verified || t.CatalogId != id) continue;
            if (!Guid.TryParse(provider,out var resolved) || resolved != t.ProviderId ||
                canonical.ContentHash != t.Input.Sha256 || canonical.LogicalSizeBytes != t.Input.Size)
                throw PhotoErrors.Unavailable("Photo catalog and journal require reconciliation.");
            return t;
        }
        throw PhotoErrors.Missing();
    }
    private async Task<Transfer> ReserveAsync(OwnerScope scope,string dir,Transfer t,CancellationToken ct)
    {
        if (t.OriginalReservation.HasValue && t.TemporaryReservation.HasValue) return t;
        var usage = await quotas.GetUsageAsync(scope,ct);
        if (!usage.EnforcementAvailable) throw PhotoErrors.Unavailable("Quota enforcement is not available.");
        if (usage.PhysicalFreeBytes is not long free || free < t.Input.Size ||
            new DriveInfo(Path.GetPathRoot(dir)!).AvailableFreeSpace < t.Input.Size)
            throw new MarbException(429,"photo_low_disk","Insufficient verified free space for staging.");
        if (!t.OriginalReservation.HasValue)
        {
            var r = await quotas.ReserveAsync(new(scope,t.Input.Size,StorageClass.Original,$"photos:{t.Id:N}:original",Lifetime),ct);
            if (r.State != ReservationState.Pending) throw PhotoErrors.Conflict("Original reservation is not pending.");
            t = t with { OriginalReservation = r.Id, LeaseExpiresAt = r.ExpiresAt };
            await PhotoJournal.SaveAsync(dir,t,ct);
        }
        if (!t.TemporaryReservation.HasValue)
        {
            var r = await quotas.ReserveAsync(new(scope,t.Input.Size,StorageClass.Temporary,$"photos:{t.Id:N}:stage",Lifetime),ct);
            if (r.State != ReservationState.Pending) throw PhotoErrors.Conflict("Staging reservation is not pending.");
            t = t with { TemporaryReservation = r.Id, LeaseExpiresAt = t.LeaseExpiresAt is DateTimeOffset previous && previous < r.ExpiresAt ? previous : r.ExpiresAt };
            await PhotoJournal.SaveAsync(dir,t,ct);
        }
        return t;
    }
    // Idempotent reserve replay rechecks live quota coverage and the disk floor before writes.
    // It does not create a new hold or extend the recorded expiry.
    private async Task ConfirmReservationsAsync(OwnerScope scope,Transfer t,CancellationToken ct)
    {
        var original = await quotas.ReserveAsync(new(scope,t.Input.Size,StorageClass.Original,$"photos:{t.Id:N}:original",Lifetime),ct);
        var stage = await quotas.ReserveAsync(new(scope,t.Input.Size,StorageClass.Temporary,$"photos:{t.Id:N}:stage",Lifetime),ct);
        if (original.Id != t.OriginalReservation || stage.Id != t.TemporaryReservation ||
            original.State != ReservationState.Pending || stage.State != ReservationState.Pending ||
            original.ExpiresAt <= DateTimeOffset.UtcNow || stage.ExpiresAt <= DateTimeOffset.UtcNow)
            throw PhotoErrors.Conflict("Photo quota reservations require reconciliation.");
    }
    private static void RequireActive(Transfer t)
    {
        if (t.Cancelled) throw PhotoErrors.Conflict("Upload was cancelled.");
        if (DateTimeOffset.UtcNow >= (t.LeaseExpiresAt ?? t.Created + Lifetime) && !t.Charged)
            throw PhotoErrors.Conflict("Upload lease expired; reconciliation is required.");
    }
    public async Task<UploadState> StartAsync(OwnerScope scope,Guid key,PhotoStart request,CancellationToken ct)
    {
        var input = Validate(request);
        if (key == Guid.Empty) throw PhotoErrors.Invalid("Idempotency-Key must be a nonempty UUID.");
        using var guard = await journal.EnterAsync(scope,ct);
        var dir = journal.Scope(scope);
        var receiptPath = PhotoJournal.ReceiptPath(dir,key);
        var receipt = await PhotoJournal.ReadAsync<StartReceipt>(receiptPath,ct);
        Transfer? t = null;
        if (receipt is not null)
        {
            if (receipt.Input != input) throw PhotoErrors.Conflict("Idempotency key reused with different metadata.");
            t = await RequireAsync(dir,receipt.UploadId,ct);
        }
        else
        {
            t = await LoadAsync(dir,key,ct);
            if (t is not null && t.Input != input)
                throw PhotoErrors.Conflict("Idempotency key reused with different metadata.");
            if (t is null)
            {
                await foreach (var candidate in PhotoJournal.Transfers(dir,ct))
                {
                    if (!candidate.Cancelled && candidate.Input.Sha256 == input.Sha256)
                    {
                        if (candidate.Input.Size != input.Size) throw PhotoErrors.Conflict("Hash length mismatch.");
                        t = candidate; break;
                    }
                }
            }
            if (t is null)
            {
                var mapping = await immich.OpenAsync(scope,null,"photos.upload",null,ct);
                t = new(key,input,mapping.ProviderUserId,DateTimeOffset.UtcNow);
                await PhotoJournal.SaveAsync(dir,t,ct);
            }
            await PhotoJournal.WriteAsync(receiptPath,new StartReceipt(t.Id,input),ct);
        }
        if (t.Cancelled) return (await AbortCleanupAsync(scope,dir,t,ct)).Public;
        if (t.Verified)
        {
            var mapping = await immich.OpenAsync(scope,t.ProviderUserId,"photos.upload",null,ct);
            await immich.VerifyAsync(mapping,t.ProviderId!.Value,t.Input,ct);
            return (await CleanupAsync(scope,dir,t,ct)).Public;
        }
        RequireActive(t);
        return (await ReserveAsync(scope,dir,t,ct)).Public;
    }
    public async Task<UploadState> StatusAsync(OwnerScope scope,Guid id,CancellationToken ct)
    {
        using var guard = await journal.EnterAsync(scope,ct);
        return (await RequireAsync(journal.Scope(scope),id,ct)).Public;
    }
    public async Task<UploadState> AppendAsync(OwnerScope scope,Guid id,long offset,long length,Stream body,CancellationToken ct)
    {
        if (offset < 0 || length <= 0 || length > options.MaxChunkBytes || options.MaxChunkBytes > 16*1024*1024)
            throw PhotoErrors.Invalid("Invalid chunk offset or length.");
        using var guard = await journal.EnterAsync(scope,ct);
        var dir = journal.Scope(scope);
        var t = await RequireAsync(dir,id,ct);
        RequireActive(t);
        if (t.Verified || t.ProviderAttempted || t.ProviderId.HasValue || !t.TemporaryReservation.HasValue || !t.OriginalReservation.HasValue ||
            offset != t.Offset || length > t.Input.Size - offset)
            throw PhotoErrors.Conflict("Upload offset or state changed; read current upload state.");
        await ConfirmReservationsAsync(scope,t,ct);
        var path = PhotoJournal.DataPath(dir,id);
        await using (var file = new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,65536,true))
        {
            if (file.Length < t.Offset) throw PhotoErrors.Conflict("Committed staged bytes are missing.");
            file.SetLength(t.Offset); // discard uncommitted tail after interruption
            file.Position = t.Offset;
            var buffer = new byte[65536];
            long remaining = length;
            while (remaining > 0)
            {
                var n = await body.ReadAsync(buffer.AsMemory(0,(int)Math.Min(buffer.Length,remaining)),ct);
                if (n == 0) throw PhotoErrors.Conflict("Chunk was interrupted.");
                await file.WriteAsync(buffer.AsMemory(0,n),ct);
                remaining -= n;
            }
            if (await body.ReadAsync(buffer.AsMemory(0,1),ct) != 0) throw PhotoErrors.Invalid("Chunk exceeded Content-Length.");
            await file.FlushAsync(ct);
            file.Flush(true);
        }
        t = t with { Offset = offset + length };
        await PhotoJournal.SaveAsync(dir,t,ct);
        return t.Public;
    }
    public async Task<UploadState> FinishAsync(OwnerScope scope,Guid id,CancellationToken ct)
    {
        using var guard = await journal.EnterAsync(scope,ct);
        var dir = journal.Scope(scope);
        var t = await RequireAsync(dir,id,ct);
        if (t.Verified)
        {
            var existing = await immich.OpenAsync(scope,t.ProviderUserId,"photos.upload",null,ct);
            await immich.VerifyAsync(existing,t.ProviderId!.Value,t.Input,ct);
            return (await CleanupAsync(scope,dir,t,ct)).Public;
        }
        RequireActive(t);
        if (t.Offset != t.Input.Size || !t.OriginalReservation.HasValue || !t.TemporaryReservation.HasValue)
            throw PhotoErrors.Conflict("Upload is not complete.");
        var path = PhotoJournal.DataPath(dir,id);
        await using (var file = new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None,65536,true))
        {
            if (file.Length < t.Offset) throw PhotoErrors.Conflict("Committed staged bytes are missing.");
            file.SetLength(t.Offset);
            if (await ImmichClient.HashAsync(file,t.Input.Size,ct) != t.Input.Sha256)
                throw PhotoErrors.Conflict("Staged original checksum differs; do not delete the device original.");
        }
        var mapping = await immich.OpenAsync(scope,t.ProviderUserId,"photos.upload",null,ct);
        if (!t.ProviderId.HasValue)
        {
            // Persist intent before sending: a lost response may have committed the provider original.
            RequireActive(t);
            await ConfirmReservationsAsync(scope,t,ct);
            if (!t.ProviderAttempted)
            {
                t = t with { ProviderAttempted = true };
                await PhotoJournal.SaveAsync(dir,t,ct);
            }
            // Immich deduplicates within its authenticated owner. A lost response can be retried.
            var providerId = await immich.UploadAsync(mapping,t,path,ct);
            t = t with { ProviderId = providerId };
            await PhotoJournal.SaveAsync(dir,t,ct);
        }
        await immich.VerifyAsync(mapping,t.ProviderId!.Value,t.Input,ct);
        if (!t.Charged)
        {
            RequireActive(t);
            var reservation = await quotas.CommitAsync(scope,t.OriginalReservation.Value,t.Input.Size,ct);
            if (reservation.State != ReservationState.Committed) throw PhotoErrors.Conflict("Original quota commit not confirmed.");
            t = t with { Charged = true };
            await PhotoJournal.SaveAsync(dir,t,ct);
        }
        if (!t.CatalogId.HasValue)
        {
            // Core must make RegisterAsync idempotent by scope/provider/reference.
            var asset = await catalog.RegisterAsync(new(scope,"photo","immich",t.ProviderId.Value.ToString("D"),
                t.Input.Size,"available",t.Input.Sha256),ct);
            if (asset.Id == Guid.Empty || asset.OwnerScope != scope || asset.LogicalSizeBytes != t.Input.Size ||
                asset.ContentHash != t.Input.Sha256)
                throw PhotoErrors.Conflict("Catalog did not confirm this original.");
            t = t with { CatalogId = asset.Id };
            await PhotoJournal.SaveAsync(dir,t,ct);
        }
        t = t with { Verified = true };
        await PhotoJournal.SaveAsync(dir,t,ct);
        return (await CleanupAsync(scope,dir,t,ct)).Public;
    }
    private async Task<Transfer> CleanupAsync(OwnerScope scope,string dir,Transfer t,CancellationToken ct)
    {
        if (!t.Verified || t.TemporaryReleased) return t;
        File.Delete(PhotoJournal.DataPath(dir,t.Id)); // staging copy only, never an engine or device original
        var r = await quotas.ReleaseAsync(scope,t.TemporaryReservation!.Value,ct);
        if (r.State is not (ReservationState.Released or ReservationState.Expired))
            throw PhotoErrors.Unavailable("Temporary reservation release not confirmed.");
        t = t with { TemporaryReleased = true };
        await PhotoJournal.SaveAsync(dir,t,ct);
        return t;
    }
    public async Task<UploadState> AbortAsync(OwnerScope scope,Guid id,CancellationToken ct)
    {
        using var guard = await journal.EnterAsync(scope,ct);
        var dir = journal.Scope(scope);
        var t = await RequireAsync(dir,id,ct);
        if (t.Verified || t.ProviderAttempted || t.ProviderId.HasValue || t.Charged)
            throw PhotoErrors.Conflict("Provider commit may exist; cancellation requires reconciliation.");
        if (!t.Cancelled)
        {
            t = t with { Cancelled = true };
            await PhotoJournal.SaveAsync(dir,t,ct);
        }
        return (await AbortCleanupAsync(scope,dir,t,ct)).Public;
    }
    private async Task<Transfer> AbortCleanupAsync(OwnerScope scope,string dir,Transfer t,CancellationToken ct)
    {
        File.Delete(PhotoJournal.DataPath(dir,t.Id));
        if (t.OriginalReservation.HasValue && !t.OriginalReleased)
        {
            var r = await quotas.ReleaseAsync(scope,t.OriginalReservation.Value,ct);
            if (r.State is not (ReservationState.Released or ReservationState.Expired))
                throw PhotoErrors.Unavailable("Original reservation release not confirmed.");
            t = t with { OriginalReleased = true };
            await PhotoJournal.SaveAsync(dir,t,ct);
        }
        if (t.TemporaryReservation.HasValue && !t.TemporaryReleased)
        {
            var r = await quotas.ReleaseAsync(scope,t.TemporaryReservation.Value,ct);
            if (r.State is not (ReservationState.Released or ReservationState.Expired))
                throw PhotoErrors.Unavailable("Temporary reservation release not confirmed.");
            t = t with { TemporaryReleased = true };
            await PhotoJournal.SaveAsync(dir,t,ct);
        }
        return t;
    }
    public async Task<Page<PhotoItem>> ListAsync(OwnerScope scope,string? cursor,int limit,string? query,bool? favorite,Guid? albumId,CancellationToken ct)
    {
        if (limit is < 1 or > 100 || query?.Length > 200) throw PhotoErrors.Invalid("Invalid page or search.");
        using var guard = await journal.EnterAsync(scope,ct);
        var dir = journal.Scope(scope);
        HashSet<Guid>? membership = null;
        if (albumId.HasValue)
        {
            var album = await PhotoJournal.ReadAsync<PhotoAlbum>(PhotoJournal.AlbumPath(dir,albumId.Value),ct) ?? throw PhotoErrors.Missing();
            membership = album.AssetIds.ToHashSet();
        }
        long ticks = long.MaxValue; Guid after = Guid.Empty;
        if (cursor is not null)
        {
            if (cursor.Length > 128) throw PhotoErrors.Invalid("Invalid cursor.");
            try
            {
                var parts = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(cursor)).Split(':');
                if (parts.Length != 2 || !long.TryParse(parts[0],out ticks) || !Guid.TryParse(parts[1],out after))
                    throw PhotoErrors.Invalid("Invalid cursor.");
            }
            catch (FormatException) { throw PhotoErrors.Invalid("Invalid cursor."); }
        }
        // Bound memory independent of library size; journal scan is linear until the indexed DB migration.
        var items = new List<PhotoItem>(limit+1);
        await foreach (var t in PhotoJournal.Transfers(dir,ct))
        {
            if (!t.Verified) continue;
            var item = t.Item;
            if (membership is not null && !membership.Contains(item.Id) ||
                favorite.HasValue && favorite != item.Favorite ||
                !string.IsNullOrEmpty(query) && !item.Name.Contains(query,StringComparison.OrdinalIgnoreCase) ||
                item.CapturedAt.UtcTicks > ticks ||
                item.CapturedAt.UtcTicks == ticks && item.Id.CompareTo(after) <= 0) continue;
            items.Add(item);
            items.Sort((a,b) => { var c = b.CapturedAt.CompareTo(a.CapturedAt); return c != 0 ? c : a.Id.CompareTo(b.Id); });
            if (items.Count > limit+1) items.RemoveAt(items.Count-1);
        }
        var page = items.Take(limit).ToArray();
        var next = items.Count > limit ? Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{page[^1].CapturedAt.UtcTicks}:{page[^1].Id:D}")) : null;
        return new(page,next);
    }
    public async Task<PhotoItem> FavoriteAsync(OwnerScope scope,Guid id,bool favorite,CancellationToken ct)
    {
        using var guard = await journal.EnterAsync(scope,ct);
        var dir = journal.Scope(scope);
        var t = await AssetAsync(scope,dir,id,ct);
        var mapping = await immich.OpenAsync(scope,t.ProviderUserId,"photos.favorite",id,ct);
        await immich.SetFavoriteAsync(mapping,t.ProviderId!.Value,favorite,ct);
        t = t with { Favorite = favorite };
        await PhotoJournal.SaveAsync(dir,t,ct);
        return t.Item;
    }
    // Both verified catalog entries must remain private, byte-valid and owned by the same provider user.
    // An intent is durable before the provider mutation; retries cannot replace a different link.
    public async Task<PhotoItem> LinkMotionAsync(OwnerScope scope,Guid stillId,Guid videoId,CancellationToken ct)
    {
        if (stillId == Guid.Empty || videoId == Guid.Empty || stillId == videoId)
            throw PhotoErrors.Invalid("Two distinct verified photo components are required.");
        using var guard = await journal.EnterAsync(scope,ct);
        var dir = journal.Scope(scope);
        var still = await AssetAsync(scope,dir,stillId,ct);
        var video = await AssetAsync(scope,dir,videoId,ct);
        if (!still.Input.MimeType.StartsWith("image/",StringComparison.Ordinal) ||
            !video.Input.MimeType.StartsWith("video/",StringComparison.Ordinal) ||
            still.ProviderUserId != video.ProviderUserId || still.ProviderId == video.ProviderId)
            throw PhotoErrors.Conflict("Motion components do not belong to a compatible private pair.");
        if ((still.MotionIntentAssetId.HasValue && still.MotionIntentAssetId != videoId) ||
            (still.MotionVideoAssetId.HasValue && still.MotionVideoAssetId != videoId))
            throw PhotoErrors.Conflict("This still has a different motion association or unresolved intent.");
        var mapping = await immich.OpenAsync(scope,still.ProviderUserId,"photos.update",stillId,ct);
        // Resolve the video separately to reauthorize both resources through the protected store.
        var videoMapping = await immich.OpenAsync(scope,video.ProviderUserId,"photos.update",videoId,ct);
        await immich.VerifyAsync(mapping,still.ProviderId!.Value,still.Input,ct);
        await immich.VerifyAsync(videoMapping,video.ProviderId!.Value,video.Input,ct);
        if (!still.MotionIntentAssetId.HasValue)
        {
            still = still with { MotionIntentAssetId = videoId };
            await PhotoJournal.SaveAsync(dir,still,ct);
        }
        await immich.LinkMotionAsync(mapping,still.ProviderId.Value,video.ProviderId.Value,ct);
        await immich.VerifyAsync(mapping,still.ProviderId.Value,still.Input,ct);
        await immich.VerifyAsync(videoMapping,video.ProviderId.Value,video.Input,ct);
        still = still with { MotionVideoAssetId = videoId };
        await PhotoJournal.SaveAsync(dir,still,ct);
        return still.Item;
    }
    public async Task<PhotoItem> GetAsync(OwnerScope scope,Guid id,CancellationToken ct)
    {
        using var guard = await journal.EnterAsync(scope,ct);
        return (await AssetAsync(scope,journal.Scope(scope),id,ct)).Item;
    }
    public async Task<HttpResponseMessage> ReadAsync(OwnerScope scope,Guid id,string variant,RangeHeaderValue? range,CancellationToken ct)
    {
        Transfer t;
        using (await journal.EnterAsync(scope,ct)) t = await AssetAsync(scope,journal.Scope(scope),id,ct);
        var mapping = await immich.OpenAsync(scope,t.ProviderUserId,
            variant=="original"?"photos.download":"photos.read",id,ct);
        return await immich.ReadAsync(mapping,t.ProviderId!.Value,variant,range,ct);
    }
    public async Task<PhotoAlbum[]> AlbumsAsync(OwnerScope scope,CancellationToken ct)
    {
        using var guard = await journal.EnterAsync(scope,ct);
        var dir = journal.Scope(scope);
        var items = new List<PhotoAlbum>();
        foreach (var path in Directory.EnumerateFiles(dir,"album-*.json"))
        {
            var a = await PhotoJournal.ReadAsync<PhotoAlbum>(path,ct);
            if (a is not null) items.Add(a);
            if (items.Count > 1000) throw PhotoErrors.Unavailable("Album catalog exceeds current supported limit.");
        }
        return items.OrderBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).ToArray();
    }
    public async Task<PhotoAlbum> PutAlbumAsync(OwnerScope scope,Guid id,AlbumInput input,CancellationToken ct)
    {
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 200 ||
            input.Name.Any(char.IsControl) || input.AssetIds is null || input.AssetIds.Length > 1000)
            throw PhotoErrors.Invalid("Invalid album.");
        using var guard = await journal.EnterAsync(scope,ct);
        var dir = journal.Scope(scope);
        var ids = input.AssetIds.ToHashSet();
        var found = new HashSet<Guid>();
        await foreach (var t in PhotoJournal.Transfers(dir,ct))
            if (t.Verified && ids.Contains(t.CatalogId!.Value)) found.Add(t.CatalogId.Value);
        if (!found.SetEquals(ids)) throw PhotoErrors.Missing();
        var album = new PhotoAlbum(id,input.Name.Trim(),input.AssetIds.Distinct().ToArray());
        var path = PhotoJournal.AlbumPath(dir,id);
        var previous = await PhotoJournal.ReadAsync<PhotoAlbum>(path,ct);
        if (previous is not null)
        {
            if (previous.Name != album.Name || !previous.AssetIds.SequenceEqual(album.AssetIds))
                throw PhotoErrors.Conflict("Album ID already exists with different contents.");
            return previous;
        }
        await PhotoJournal.WriteAsync(path,album,ct);
        return album;
    }
}
