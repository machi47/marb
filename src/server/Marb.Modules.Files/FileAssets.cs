using System.Security.Cryptography;
using System.Text;
using Marb.Contracts;

namespace Marb.Modules.Files;

internal sealed record AssetHint(Guid Id);
public sealed class FileAssets(FileJournal journal,IAssetCatalog catalog,IProviderAssetResolver resolver)
{
    internal static string Reference(DriveContext c,string providerId)=>c.Binding+":"+providerId;
    private string PathFor(DriveContext c,string providerId)
    {
        var key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Reference(c,providerId)))).ToLowerInvariant();
        return journal.ReceiptPath(c.Scope,"asset-"+key);
    }
    internal async Task RememberAsync(DriveContext c,string providerId,Guid id,CancellationToken ct)
    {
        var asset=await catalog.GetAsync(c.Scope,id,ct);
        if(asset is null||asset.Kind!="file"||asset.Provider!="nextcloud"||
           await resolver.ResolveAsync(c.Scope,id,"nextcloud",ct)!=Reference(c,providerId))
            throw new MarbException(503,"files_catalog_mismatch","File catalog mapping needs reconciliation.");
        await FileJournal.WriteAsync(PathFor(c,providerId),new AssetHint(id),ct);
    }
    internal async Task<Asset?> FindAsync(DriveContext c,string providerId,CancellationToken ct)
    {
        var hint=await FileJournal.ReadAsync<AssetHint>(PathFor(c,providerId),ct);
        if(hint is null)return null;
        var asset=await catalog.GetAsync(c.Scope,hint.Id,ct);
        if(asset is null||asset.Kind!="file"||asset.Provider!="nextcloud"||
           await resolver.ResolveAsync(c.Scope,hint.Id,"nextcloud",ct)!=Reference(c,providerId))
            throw new MarbException(503,"files_catalog_mismatch","File catalog mapping needs reconciliation.");
        return asset;
    }
    internal async Task StateAsync(DriveContext c,string providerId,string state,CancellationToken ct)
    {
        var asset=await FindAsync(c,providerId,ct);
        if(asset is null||asset.State==state)return;
        if(asset.State is not ("available" or "trashed"))
            throw new MarbException(409,"files_catalog_state","File catalog state needs reconciliation.");
        await catalog.UpdateAsync(c.Scope,asset.Id,asset.Version,asset.LogicalSizeBytes,state,asset.ContentHash,ct);
    }
}
