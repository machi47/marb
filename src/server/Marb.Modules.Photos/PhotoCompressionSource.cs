using Marb.Contracts;
using Marb.Modules.Compression;
using Marb.Workers.Media;
using System.Net;

namespace Marb.Modules.Photos;

/// <summary>
/// Trusted provider adapter for lane 07's admitted, actor-bound job. The core catalog
/// and immutable verified upload record determine identity, never a caller path.
/// The compression engine independently checks every byte in its private snapshot.
/// </summary>
internal sealed class PhotoCompressionSource(PhotoJournal journal,IAssetCatalog catalog,
    IProviderAssetResolver resolver,IPhotoActorAccountResolver accounts,ImmichClient immich)
    : ICompressionProviderSource
{
    public string Provider=>"immich";

    public async Task<SourceSnapshot> OpenOriginalAsync(Principal actor,Asset asset,string providerReference,CancellationToken ct)
    {
        var scope=asset.OwnerScope;
        if(!actor.IsValid||!scope.IsValid||scope.Kind!=ScopeKind.PrivateUser||
           actor.HouseholdId!=scope.HouseholdId||asset.Id==Guid.Empty)
            throw new MarbException(403,"photo_source_denied","Photo original access is not permitted.");
        if(asset.Provider!=Provider||asset.Kind is not ("photo" or "video")||asset.State!="ready"||
           asset.Version<1||asset.LogicalSizeBytes<=0||
           !BoundedIo.IsSha256(asset.ContentHash)||!Guid.TryParseExact(providerReference,"D",out var providerId)||providerId==Guid.Empty)
            throw new CompressionFailure("source_changed");

        // Reauthorize the supplied real session with lane 08, before accessing private metadata.
        var mapping=await accounts.ResolveForActorAsync(actor,scope,"photos.download",asset.Id,ct);
        Transfer transfer;
        using(await journal.EnterAsync(scope,ct))
        {
            var current=await catalog.GetAsync(scope,asset.Id,ct);
            var reference=await resolver.ResolveAsync(scope,asset.Id,Provider,ct);
            transfer=await journal.Metadata.ByAssetAsync(scope,asset.Id,ct)
                ??throw new CompressionFailure("source_changed");
            if(current!=asset||reference!=providerReference||!transfer.Verified||!transfer.Charged||
               transfer.CatalogId!=asset.Id||transfer.ProviderId!=providerId||
               transfer.ProviderUserId!=mapping.ProviderUserId||
               transfer.Input.Size!=asset.LogicalSizeBytes||
               !StringComparer.Ordinal.Equals(transfer.Input.Sha256,asset.ContentHash))
                throw new CompressionFailure("source_changed");
        }

        await immich.ConfirmAccountAsync(mapping,transfer.ProviderUserId,ct);
        HttpResponseMessage? response=null;
        try
        {
            response=await immich.ReadAsync(mapping,providerId,"original",null,ct);
            var headers=response.Content.Headers;
            var mime=headers.ContentType?.MediaType??"application/octet-stream";
            if(response.StatusCode!=HttpStatusCode.OK||headers.ContentRange is not null||
               (headers.ContentLength.HasValue&&headers.ContentLength!=asset.LogicalSizeBytes)||
               headers.ContentEncoding.Any(x=>!x.Equals("identity",StringComparison.OrdinalIgnoreCase))||
               !(mime.Equals("application/octet-stream",StringComparison.OrdinalIgnoreCase)||
                 mime.Equals(transfer.Input.MimeType,StringComparison.OrdinalIgnoreCase)))
                throw new CompressionFailure("source_changed");
            var stream=await response.Content.ReadAsStreamAsync(ct);
            // Until native motion/sidecar/HDR detection and independent device fixtures are
            // qualified, all Immich originals are classified as potentially paired. That
            // permits only the byte-exact reversible archive policy. No transcoding of
            // uncertain data and never a replacement of the original.
            var info=new OriginalInfo(asset.LogicalSizeBytes,asset.ContentHash!,
                SourceFormat.Other,transfer.Input.ModifiedAt.ToUniversalTime(),HasPairedAssets:true);
            var result=new SourceSnapshot(stream,info,new ResponseOwner(response));
            response=null; // ownership moved to snapshot
            return result;
        }
        finally{response?.Dispose();}
    }

    private sealed class ResponseOwner(HttpResponseMessage response):IAsyncDisposable
    {
        public ValueTask DisposeAsync(){response.Dispose();return ValueTask.CompletedTask;}
    }
}
