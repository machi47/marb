using System.Net.Http.Headers;
using Marb.Contracts;
namespace Marb.Modules.Photos;

internal sealed class PhotoService(PhotoOptions options, PhotoJournal journal, ImmichClient immich,
    IQuotaReservations quotas, IAssetCatalog catalog, IProviderAssetResolver resolver,IPhotoExpiredQuotaRecovery? expiredRecovery=null)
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
    private IPhotoMetadata Metadata=>journal.Metadata;
    private PhotoCleanup Cleanup=>new(journal,quotas);
    private Task<Transfer?> LoadAsync(OwnerScope scope,Guid id,CancellationToken ct)=>Metadata.GetAsync(scope,id,ct);
    private async Task<Transfer> RequireAsync(OwnerScope scope,Guid id,CancellationToken ct)=>
        await LoadAsync(scope,id,ct)??throw PhotoErrors.Missing();
    private async Task<Transfer> AssetAsync(OwnerScope scope,string dir,Guid id,CancellationToken ct)
    {
        var canonical = await catalog.GetAsync(scope,id,ct);
        if (canonical is null || canonical.OwnerScope != scope || canonical.Provider != "immich" ||
            canonical.State is not ("ready" or "available"))
            throw PhotoErrors.Missing();
        var provider = await resolver.ResolveAsync(scope,id,"immich",ct);
        var t=await Metadata.ByAssetAsync(scope,id,ct)??throw PhotoErrors.Missing();
        if(!Guid.TryParse(provider,out var resolved)||resolved!=t.ProviderId||
            canonical.ContentHash!=t.Input.Sha256||canonical.LogicalSizeBytes!=t.Input.Size)
            throw PhotoErrors.Unavailable("Photo catalog and journal require reconciliation.");
        return t;
    }
    private async Task ConfirmCatalogAsync(OwnerScope scope,Transfer t,CancellationToken ct)
    {
        if(!t.Charged||!t.CatalogId.HasValue||!t.ProviderId.HasValue)
            throw PhotoErrors.Conflict("Original charge and catalog identity are not confirmed.");
        var asset=await catalog.GetAsync(scope,t.CatalogId.Value,ct);
        var reference=await resolver.ResolveAsync(scope,t.CatalogId.Value,"immich",ct);
        if(asset is null||asset.OwnerScope!=scope||asset.Provider!="immich"||
           asset.State is not ("ready" or "available")||asset.LogicalSizeBytes!=t.Input.Size||
           asset.ContentHash!=t.Input.Sha256||!Guid.TryParse(reference,out var provider)||provider!=t.ProviderId)
            throw PhotoErrors.Conflict("Original catalog and provider identity require reconciliation.");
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
            if(!t.OriginalReservationAttempted){t=t with{OriginalReservationAttempted=true};await Metadata.SaveAsync(scope,t,ct);}
            var r = await quotas.ReserveAsync(new(scope,t.Input.Size,StorageClass.Original,$"photos:{t.Id:N}:original",Lifetime),ct);
            if (r.State != ReservationState.Pending) throw PhotoErrors.Conflict("Original reservation is not pending.");
            t = t with { OriginalReservation = r.Id, LeaseExpiresAt = r.ExpiresAt };
            await Metadata.SaveAsync(scope,t,ct);
        }
        if (!t.TemporaryReservation.HasValue)
        {
            if(!t.TemporaryReservationAttempted){t=t with{TemporaryReservationAttempted=true};await Metadata.SaveAsync(scope,t,ct);}
            var r = await quotas.ReserveAsync(new(scope,t.Input.Size,StorageClass.Temporary,$"photos:{t.Id:N}:stage",Lifetime),ct);
            if (r.State != ReservationState.Pending) throw PhotoErrors.Conflict("Staging reservation is not pending.");
            t = t with { TemporaryReservation = r.Id, LeaseExpiresAt = t.LeaseExpiresAt is DateTimeOffset previous && previous < r.ExpiresAt ? previous : r.ExpiresAt };
            await Metadata.SaveAsync(scope,t,ct);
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
        if (DateTimeOffset.UtcNow >= t.Expiry && !t.Charged)
            throw PhotoErrors.Conflict("Upload lease expired; reconciliation is required.");
    }
    public async Task<UploadState> StartAsync(OwnerScope scope,Guid key,PhotoStart request,CancellationToken ct)
    {
        var input = Validate(request);
        if (key == Guid.Empty) throw PhotoErrors.Invalid("Idempotency-Key must be a nonempty UUID.");
        using var guard = await journal.EnterAsync(scope,ct);
        var dir = journal.Scope(scope);
        var receipt = await Metadata.GetReceiptAsync(scope,key,ct);
        Transfer? t = null;
        if (receipt is not null)
        {
            if (receipt.Input != input) throw PhotoErrors.Conflict("Idempotency key reused with different metadata.");
            t = await RequireAsync(scope,receipt.UploadId,ct);
        }
        else
        {
            t = await LoadAsync(scope,key,ct);
            if (t is not null && t.Input != input)
                throw PhotoErrors.Conflict("Idempotency key reused with different metadata.");
            if (t is null)
            {
                t=await Metadata.ByHashAsync(scope,input.Sha256,ct);
                if(t is not null&&t.Input.Size!=input.Size)throw PhotoErrors.Conflict("Hash length mismatch.");
                if(t is not null&&t.MayAbort&&t.Expiry<=DateTimeOffset.UtcNow)
                {
                    await Cleanup.AbortAsync(scope,t,ct);t=null;
                }
            }
            if (t is null)
            {
                var mapping = await immich.OpenAsync(scope,null,"photos.upload",null,ct);
                t = new(key,input,mapping.ProviderUserId,DateTimeOffset.UtcNow);
                await Metadata.SaveAsync(scope,t,ct);
            }
            await Metadata.SaveReceiptAsync(scope,key,new StartReceipt(t.Id,input),ct);
        }
        if(t.Cancelled||(t.MayAbort&&t.Expiry<=DateTimeOffset.UtcNow))
            return (await Cleanup.AbortAsync(scope,t,ct)).Public;
        if (t.Verified)
        {
            var mapping = await immich.OpenAsync(scope,t.ProviderUserId,"photos.upload",null,ct);
            await immich.VerifyAsync(mapping,t.ProviderId!.Value,t.Input,ct);
            await ConfirmCatalogAsync(scope,t,ct);
            return (await Cleanup.VerifiedAsync(scope,t,ct)).Public;
        }
        if(t.ProviderAttempted&&t.Offset==t.Input.Size&&t.OriginalReservation.HasValue&&t.TemporaryReservation.HasValue)
            return t.Public; // complete can reconcile an expired provider intent
        RequireActive(t);
        return (await ReserveAsync(scope,dir,t,ct)).Public;
    }
    public async Task<UploadState> StatusAsync(OwnerScope scope,Guid id,CancellationToken ct)
    {
        using var guard = await journal.EnterAsync(scope,ct);
        return (await RequireAsync(scope,id,ct)).Public;
    }
    public async Task<UploadState> AppendAsync(OwnerScope scope,Guid id,long offset,long length,Stream body,CancellationToken ct)
    {
        if (offset < 0 || length <= 0 || length > options.MaxChunkBytes || options.MaxChunkBytes > 16*1024*1024)
            throw PhotoErrors.Invalid("Invalid chunk offset or length.");
        using var guard = await journal.EnterAsync(scope,ct);
        var dir = journal.Scope(scope);
        var t = await RequireAsync(scope,id,ct);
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
        await Metadata.SaveAsync(scope,t,ct);
        return t.Public;
    }
    public async Task<UploadState> FinishAsync(OwnerScope scope,Guid id,CancellationToken ct)
    {
        using var guard = await journal.EnterAsync(scope,ct);
        var dir = journal.Scope(scope);
        var t = await RequireAsync(scope,id,ct);
        if (t.Verified)
        {
            var existing = await immich.OpenAsync(scope,t.ProviderUserId,"photos.upload",null,ct);
            await immich.VerifyAsync(existing,t.ProviderId!.Value,t.Input,ct);
            await ConfirmCatalogAsync(scope,t,ct);
            return (await Cleanup.VerifiedAsync(scope,t,ct)).Public;
        }
        if(t.Cancelled)throw PhotoErrors.Conflict("Upload was cancelled.");
        if(!t.ProviderAttempted)RequireActive(t);
        if (t.Offset != t.Input.Size || !t.OriginalReservation.HasValue || !t.TemporaryReservation.HasValue)
            throw PhotoErrors.Conflict("Upload is not complete.");
        var path = PhotoJournal.DataPath(dir,id);
        var mapping = await immich.OpenAsync(scope,t.ProviderUserId,"photos.upload",null,ct);
        if (!t.ProviderId.HasValue)
        {
            // A stage may contain an uncommitted tail; hash only the exact accepted length.
            await using (var file = new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None,65536,true))
            {
                if(file.Length<t.Offset)throw PhotoErrors.Conflict("Committed staged bytes are missing.");
                file.SetLength(t.Offset);
                if(await ImmichClient.HashAsync(file,t.Input.Size,ct)!=t.Input.Sha256)
                    throw PhotoErrors.Conflict("Staged original checksum differs; do not delete the device original.");
            }
            Guid providerId;
            if(t.Expiry<=DateTimeOffset.UtcNow)
            {
                // Never start/retry a provider write using an expired hold. A lost response
                // may have committed; use owner-scoped read-only SHA1 lookup followed by SHA256.
                if(!t.ProviderAttempted)throw PhotoErrors.Conflict("Upload lease expired.");
                providerId=await immich.FindCommittedAsync(mapping,t,path,ct)??
                    throw PhotoErrors.Conflict("Expired provider intent is unresolved; no reservation released.");
            }
            else
            {
                await ConfirmReservationsAsync(scope,t,ct);
                if(!t.ProviderAttempted)
                {
                    t=t with{ProviderAttempted=true};
                    await Metadata.SaveAsync(scope,t,ct);
                }
                RequireActive(t);
                providerId=await immich.UploadAsync(mapping,t,path,ct);
            }
            t=t with{ProviderId=providerId};
            await Metadata.SaveAsync(scope,t,ct);
        }
        await immich.VerifyAsync(mapping,t.ProviderId!.Value,t.Input,ct);
        if(!t.Charged)
        {
            Reservation reservation;
            try
            {
                // Normal commit is replayable even if a previous commit response was lost.
                reservation=await quotas.CommitAsync(scope,t.OriginalReservation.Value,t.Input.Size,ct);
            }
            catch(MarbException e)when(e.Status==409&&t.Expiry<=DateTimeOffset.UtcNow&&expiredRecovery is not null)
            {
                // The adapter only accepts an already verified immutable provider output.
                reservation=await expiredRecovery.RecoverAsync(scope,t.OriginalReservation.Value,t.Input.Size,ct);
            }
            if(reservation.Id!=t.OriginalReservation||reservation.Scope!=scope||
               reservation.Class!=StorageClass.Original||reservation.State!=ReservationState.Committed)
                throw PhotoErrors.Conflict("Original quota commit not confirmed.");
            t=t with{Charged=true};
            await Metadata.SaveAsync(scope,t,ct);
        }
        if (!t.CatalogId.HasValue)
        {
            // Core must make RegisterAsync idempotent by scope/provider/reference.
            var asset = await catalog.RegisterAsync(new(scope,"photo","immich",t.ProviderId.Value.ToString("D"),
                t.Input.Size,"ready",t.Input.Sha256),ct);
            if (asset.Id == Guid.Empty || asset.OwnerScope != scope || asset.LogicalSizeBytes != t.Input.Size ||
                asset.ContentHash != t.Input.Sha256 || asset.Provider!="immich" || asset.State!="ready")
                throw PhotoErrors.Conflict("Catalog did not confirm this original.");
            t = t with { CatalogId = asset.Id };
            await Metadata.SaveAsync(scope,t,ct);
        }
        await ConfirmCatalogAsync(scope,t,ct);
        t = t with { Verified = true };
        await Metadata.SaveAsync(scope,t,ct);
        return (await Cleanup.VerifiedAsync(scope,t,ct)).Public;
    }
    public async Task<UploadState> AbortAsync(OwnerScope scope,Guid id,CancellationToken ct)
    {
        using var guard=await journal.EnterAsync(scope,ct);
        return (await Cleanup.AbortAsync(scope,await RequireAsync(scope,id,ct),ct)).Public;
    }
    public async Task<Page<PhotoItem>> ListAsync(OwnerScope scope,string? cursor,int limit,string? query,bool? favorite,Guid? albumId,CancellationToken ct)
    {
        if (limit is < 1 or > 100 || query?.Length > 200) throw PhotoErrors.Invalid("Invalid page or search.");
        using var guard = await journal.EnterAsync(scope,ct);
        var dir = journal.Scope(scope);
        Guid[]? membership = null;
        if (albumId.HasValue)
        {
            var album=await Metadata.GetAlbumAsync(scope,albumId.Value,ct)??throw PhotoErrors.Missing();
            membership=album.AssetIds.ToArray();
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
        var items=await Metadata.ListAsync(scope,ticks,after,limit+1,query,favorite,membership,ct);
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
        await Metadata.SaveAsync(scope,t,ct);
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
            await Metadata.SaveAsync(scope,still,ct);
        }
        await immich.LinkMotionAsync(mapping,still.ProviderId.Value,video.ProviderId.Value,ct);
        await immich.VerifyAsync(mapping,still.ProviderId.Value,still.Input,ct);
        await immich.VerifyAsync(videoMapping,video.ProviderId.Value,video.Input,ct);
        still = still with { MotionVideoAssetId = videoId };
        await Metadata.SaveAsync(scope,still,ct);
        return still.Item;
    }
    public async Task<PhotoItem> GetAsync(OwnerScope scope,Guid id,CancellationToken ct)
    {
        using var guard = await journal.EnterAsync(scope,ct);
        return (await AssetAsync(scope,journal.Scope(scope),id,ct)).Item;
    }
    public async Task<HttpResponseMessage> ReadAsync(OwnerScope scope,Guid id,string variant,RangeHeaderValue? range,CancellationToken ct,string? ifMatch=null)
    {
        Transfer t;
        using (await journal.EnterAsync(scope,ct)) t = await AssetAsync(scope,journal.Scope(scope),id,ct);
        PhotoByteRange? selected=null;
        if(variant=="original")
        {
            if(ifMatch is not null&&ifMatch!=PhotoMediaRules.OriginalTag(t.Input.Sha256))
                throw new MarbException(412,"photo_version_changed","Original version does not match the selected asset.");
            if(range is not null)
            {
                selected=PhotoMediaRules.Normalize(range,t.Input.Size);
                if(selected is null)return PhotoMediaRules.Unsatisfiable(t.Input.Size);
                range=selected.Value.Header;
            }
        }
        else if(ifMatch is not null)throw PhotoErrors.Invalid("Conditional version checks are supported for originals only.");
        var mapping = await immich.OpenAsync(scope,t.ProviderUserId,
            variant=="original"?"photos.download":"photos.read",id,ct);
        var response=await immich.ReadAsync(mapping,t.ProviderId!.Value,variant,range,ct);
        try
        {
            if(variant=="original")PhotoMediaRules.ConfirmOriginal(response,t.Input,selected);
            return response;
        }
        catch{response.Dispose();throw;}
    }
    public async Task<PhotoAlbum[]> AlbumsAsync(OwnerScope scope,CancellationToken ct)
    {
        using var guard = await journal.EnterAsync(scope,ct);
        var dir = journal.Scope(scope);
        return await Metadata.AlbumsAsync(scope,ct);
    }
    public async Task<PhotoAlbum> PutAlbumAsync(OwnerScope scope,Guid id,AlbumInput input,CancellationToken ct)
    {
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 200 ||
            input.Name.Any(char.IsControl) || input.AssetIds is null || input.AssetIds.Length > 1000)
            throw PhotoErrors.Invalid("Invalid album.");
        using var guard = await journal.EnterAsync(scope,ct);
        var dir = journal.Scope(scope);
        foreach(var assetId in input.AssetIds.Distinct())
            if(await Metadata.ByAssetAsync(scope,assetId,ct) is null)throw PhotoErrors.Missing();
        var album = new PhotoAlbum(id,input.Name.Trim(),input.AssetIds.Distinct().ToArray());
        var previous=await Metadata.GetAlbumAsync(scope,id,ct);
        if (previous is not null)
        {
            if (previous.Name != album.Name || !previous.AssetIds.SequenceEqual(album.AssetIds))
                throw PhotoErrors.Conflict("Album ID already exists with different contents.");
            return previous;
        }
        await Metadata.SaveAlbumAsync(scope,album,ct);
        return album;
    }
}
