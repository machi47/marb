using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Net.Http.Headers;
using Marb.Contracts;
using Marb.Modules.Authorization;
using Microsoft.AspNetCore.DataProtection;

namespace Marb.Modules.Files;

public sealed record FileEntry(Guid id,string locator,string name,bool directory,long? sizeBytes,string? etag,DateTimeOffset? modifiedAt,Guid? assetId=null);
internal sealed record FileLocator(OwnerScope Scope,string Binding,string Path,string ProviderId);
internal sealed record FileCursor(OwnerScope Scope,string Binding,string Folder,string Query,string After);
internal sealed record DriveContext(Principal Principal,OwnerScope Scope,NextcloudAccount Account,string Binding);

public sealed class FilesAccess(ICurrentPrincipal current,IResourceAuthorizer authorizer,
    FilesConfiguration config,NextcloudDav dav,IDataProtectionProvider protection,ProviderCredentialStore credentials,FileAssets assets,IAssetCatalog catalog,IProviderAssetResolver resolver)
{
    private readonly IDataProtector locators=protection.CreateProtector("Marb.Files.Locator.v1");
    private readonly IDataProtector cursors=protection.CreateProtector("Marb.Files.Cursor.v1");
    internal async Task<DriveContext> GetAsync(string operation,CancellationToken ct)
    {
        var principal=await current.GetAsync(ct);
        if(principal is null||!principal.IsValid)throw new MarbException(401,"unauthenticated","A valid Marb session is required.");
        var scope=new OwnerScope(principal.HouseholdId,ScopeKind.PrivateUser,principal.UserId);
        if(!await authorizer.AuthorizeAsync(principal,scope,operation,null,ct))Deny();
        var account=config.Account(await credentials.ResolveAsync(principal,scope,"nextcloud",operation,null,ct));
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        if(!await dav.IsCompatibleAsync(account.BaseUri,deadline.Token))
            throw new MarbException(503,"files_provider_version","The pinned file provider is unavailable or incompatible.");
        return new(principal,scope,account,FilesConfiguration.Binding(account));
    }
    private static void Deny()=>throw new MarbException(403,"forbidden","Access is not permitted.");
    internal static Guid ResourceId(DriveContext c,string providerId)=>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"marb-files/v1/{c.Scope.HouseholdId:N}/{c.Scope.ScopeId:N}/{c.Binding}/{providerId}"))[..16]);
    internal async Task<(DriveContext Context,DavItem Item,Asset Asset)> SharedAsync(Guid ownerId,Guid assetId,string operation,CancellationToken ct)
    {
        var principal=await current.GetAsync(ct);
        if(principal is null||!principal.IsValid)throw new MarbException(401,"unauthenticated","A valid Marb session is required.");
        if(ownerId==Guid.Empty||assetId==Guid.Empty||operation is not ("files.read" or "files.download"))Deny();
        var scope=new OwnerScope(principal.HouseholdId,ScopeKind.PrivateUser,ownerId);
        if(!await authorizer.AuthorizeAsync(principal,scope,operation,assetId,ct))Deny();
        var asset=await catalog.GetAsync(scope,assetId,ct);
        if(asset is null||asset.Kind!="file"||asset.Provider!="nextcloud"||asset.State!="available")
            throw new MarbException(404,"files_not_found","File not found.");
        var reference=await resolver.ResolveAsync(scope,assetId,"nextcloud",ct);
        var account=config.Account(await credentials.ResolveAsync(principal,scope,"nextcloud",operation,assetId,ct));
        var binding=FilesConfiguration.Binding(account);
        if(reference is null||!reference.StartsWith(binding+":",StringComparison.Ordinal))
            throw new MarbException(404,"files_not_found","File not found.");
        var c=new DriveContext(principal,scope,account,binding);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        if(!await dav.IsCompatibleAsync(account.BaseUri,deadline.Token))
            throw new MarbException(503,"files_provider_version","The pinned file provider is unavailable or incompatible.");
        var item=await dav.FindByIdAsync(account,reference[(binding.Length+1)..],ct);
        if(item.Size!=asset.LogicalSizeBytes)
            throw new MarbException(409,"files_catalog_state","File catalog state needs reconciliation.");
        await RevalidateSharedAsync(c,assetId,operation,ct);
        return (c,item,asset);
    }
    internal async Task RevalidateSharedAsync(DriveContext c,Guid assetId,string operation,CancellationToken ct)
    {
        var principal=await current.GetAsync(ct);
        if(principal is null||!principal.IsValid||principal.SessionId!=c.Principal.SessionId||
           principal.UserId!=c.Principal.UserId||principal.HouseholdId!=c.Principal.HouseholdId)Deny();
        if(!await authorizer.AuthorizeAsync(principal!,c.Scope,operation,assetId,ct))Deny();
        var asset=await catalog.GetAsync(c.Scope,assetId,ct);
        if(asset is null||asset.State!="available")Deny();
        var account=config.Account(await credentials.ResolveAsync(principal!,c.Scope,"nextcloud",operation,assetId,ct));
        if(FilesConfiguration.Binding(account)!=c.Binding||account.Password!=c.Account.Password)Deny();
    }
    internal async Task<FileEntry> CatalogEntryAsync(DriveContext c,DavItem item,CancellationToken ct)
    {
        var result=Entry(c,item);
        if(item.Directory)return result;
        var asset=await assets.FindAsync(c,item.ProviderId,ct);
        return asset is {State:"available"}?result with{assetId=asset.Id}:result;
    }
    internal async Task RevalidateAsync(DriveContext c,string operation,CancellationToken ct)
    {
        var principal=await current.GetAsync(ct);
        if(principal is null||!principal.IsValid||principal.SessionId!=c.Principal.SessionId||
            principal.UserId!=c.Principal.UserId||principal.HouseholdId!=c.Principal.HouseholdId)Deny();
        var account=config.Account(await credentials.ResolveAsync(principal!,c.Scope,"nextcloud",operation,null,ct));
        if(FilesConfiguration.Binding(account)!=c.Binding || account.Password!=c.Account.Password)
            throw new MarbException(409,"files_binding_changed","Provider binding changed. Retry the request.");
    }
    internal async Task RequireAsync(DriveContext c,string operation,DavItem item,CancellationToken ct)
    {
        if(!await PermittedAsync(c,operation,item,ct))Deny();
    }
    internal ValueTask<bool> PermittedAsync(DriveContext c,string operation,DavItem item,CancellationToken ct)=>
        authorizer.AuthorizeAsync(c.Principal,c.Scope,operation,ResourceId(c,item.ProviderId),ct);
    private static T Unprotect<T>(IDataProtector protector,string value) where T:class
    {
        if(string.IsNullOrEmpty(value)||value.Length>16384)
            throw new MarbException(400,"files_invalid_locator","Invalid file reference.");
        try{return JsonSerializer.Deserialize<T>(protector.Unprotect(value))??throw new JsonException();}
        catch(Exception e) when(e is CryptographicException or JsonException or FormatException)
        {throw new MarbException(404,"files_not_found","File or folder not found.");}
    }
    internal FileEntry Entry(DriveContext c,DavItem item)=>new(ResourceId(c,item.ProviderId),
        locators.Protect(JsonSerializer.Serialize(new FileLocator(c.Scope,c.Binding,item.Path,item.ProviderId))),
        item.Path.Length==0?"Files":DrivePath.Leaf(item.Path),item.Directory,item.Size,item.ETag,item.Modified);
    internal async Task<DavItem> ResolveAsync(DriveContext c,string? token,string operation,bool allowRoot,CancellationToken ct)
    {
        if(token is null && allowRoot)
        {
            var root=await dav.StatAsync(c.Account,"",ct);
            if(!NextcloudDav.IsPersonal(c.Account,root))Deny();
            await RequireAsync(c,operation,root,ct);
            return root;
        }
        var reference=Unprotect<FileLocator>(locators,token??"");
        if(reference.Scope!=c.Scope||reference.Binding!=c.Binding)throw new MarbException(404,"files_not_found","File or folder not found.");
        if(!await authorizer.AuthorizeAsync(c.Principal,c.Scope,operation,ResourceId(c,reference.ProviderId),ct))Deny();
        var item=await dav.StatAsync(c.Account,reference.Path,ct);
        if(!NextcloudDav.IsPersonal(c.Account,item))Deny();
        if(item.ProviderId!=reference.ProviderId)throw new MarbException(409,"files_stale_locator","File changed; refresh its folder.");
        return item;
    }
    internal async Task<Page<FileEntry>> PageAsync(DriveContext c,string? folder,string? term,string? cursor,int? requested,CancellationToken ct)
    {
        int limit=requested??100;
        if(limit is <1 or >100)throw new MarbException(400,"files_invalid_limit","Limit must be 1–100.");
        var parent=await ResolveAsync(c,folder,"files.read",true,ct);
        if(!parent.Directory)throw new MarbException(409,"files_not_directory","Expected a folder.");
        var query=term??"";
        var after="";
        if(cursor is not null)
        {
            var state=Unprotect<FileCursor>(cursors,cursor);
            if(state.Scope!=c.Scope||state.Binding!=c.Binding||state.Folder!=parent.ProviderId||state.Query!=query)
                throw new MarbException(400,"files_invalid_cursor","Cursor does not match this query.");
            after=state.After;
        }
        var items=term is null?await dav.ListAsync(c.Account,parent.Path,ct):await dav.SearchAsync(c.Account,parent.Path,term,ct);
        var visible=new List<DavItem>();
        foreach(var item in items.OrderBy(x=>x.Path,StringComparer.Ordinal))
        {
            if(item.Path==parent.Path||string.CompareOrdinal(item.Path,after)<=0)continue;
            // Search does not expose mount-type: stat each candidate before granting visibility.
            var actual=term is null?item:await dav.StatAsync(c.Account,item.Path,ct);
            if(actual.ProviderId!=item.ProviderId||!NextcloudDav.IsPersonal(c.Account,actual))continue;
            if(await PermittedAsync(c,"files.read",actual,ct))visible.Add(actual);
            if(visible.Count>limit)break;
        }
        var page=visible.Take(limit).ToArray();
        var entries=new List<FileEntry>(page.Length);
        foreach(var item in page)entries.Add(await CatalogEntryAsync(c,item,ct));
        return new Page<FileEntry>(entries,
            visible.Count>limit?cursors.Protect(JsonSerializer.Serialize(new FileCursor(c.Scope,c.Binding,parent.ProviderId,query,page[^1].Path))):null);
    }
    internal async Task EnsureFreeNameAsync(DriveContext c,string folder,string name,CancellationToken ct)
    {
        var key=DrivePath.CollisionKey(name);
        if((await dav.ListAsync(c.Account,folder,ct)).Any(x=>DrivePath.CollisionKey(DrivePath.Leaf(x.Path))==key))
            throw new MarbException(409,"files_name_conflict","A file or folder with that name already exists.");
    }
    internal static EntityTagHeaderValue StrongTag(string? value)
    {
        if(!EntityTagHeaderValue.TryParse(value,out var tag)||tag.IsWeak||tag==EntityTagHeaderValue.Any)
            throw new MarbException(409,"files_version_required","A current strong file version is required.");
        return tag;
    }
}
