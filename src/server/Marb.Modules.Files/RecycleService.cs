using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Marb.Contracts;
using Microsoft.AspNetCore.DataProtection;

namespace Marb.Modules.Files;

public sealed record TrashFile(string locator,string etag);
public sealed record TrashEntry(Guid id,string name,DateTimeOffset deletedAt,long sizeBytes,string state);
internal sealed record RecycleRecord(Guid Id,OwnerScope Scope,string Binding,string ProviderId,string OriginalPath,string ParentId,
    string OriginalTag,long Size,DateTimeOffset DeletedAt,string Phase,string RequestHash,FileEntry? Restored=null);

/// <summary>Reversible no-overwrite MOVE into a private provider collection. Retain
/// all logical charges and provider bytes. Native auto-expiring trash is not used.</summary>
public sealed class RecycleService(FilesAccess access,NextcloudDav dav,FileJournal journal,FileAssets assets,IDataProtectionProvider protection)
{
    private readonly IDataProtector cursor=protection.CreateProtector("Marb.Files.RecycleCursor.v1");
    private sealed record Cursor(OwnerScope Scope,string Binding,Guid After);
    private string PathFor(DriveContext c,Guid id)=>journal.UploadPath(c.Scope,id,".recycle.json");
    private static TrashEntry View(RecycleRecord r)=>new(r.Id,DrivePath.Leaf(r.OriginalPath),r.DeletedAt,r.Size,r.Phase);
    private async Task<RecycleRecord> LoadAsync(DriveContext c,Guid id,CancellationToken ct)
    {
        var r=await FileJournal.ReadAsync<RecycleRecord>(PathFor(c,id),ct);
        if(r is null||r.Scope!=c.Scope||r.Binding!=c.Binding||r.Id!=id)
            throw new MarbException(404,"files_trash_not_found","Recycle entry not found.");
        return r;
    }
    private Task SaveAsync(DriveContext c,RecycleRecord r,CancellationToken ct)=>FileJournal.WriteAsync(PathFor(c,r.Id),r,ct);
    private async Task<DavItem?> OriginalAsync(DriveContext c,RecycleRecord r,CancellationToken ct)
    {
        try{return await dav.StatAsync(c.Account,r.OriginalPath,ct);}
        catch(MarbException e)when(e.Status==404){return null;}
    }
    private static void Match(RecycleRecord r,DavItem item)
    {
        if(item.Directory||item.ProviderId!=r.ProviderId||item.Size!=r.Size)
            throw new MarbException(409,"files_trash_conflict","Recycle entry changed; reconciliation required.");
    }
    public async Task<TrashEntry> TrashAsync(TrashFile request,string key,CancellationToken ct)
    {
        var c=await access.GetAsync("files.delete",ct);
        var id=FileJournal.UploadId(FileJournal.Key(c.Scope,"trash."+FileJournal.Key(c.Scope,key)));
        var fingerprint=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));
        await using var lease=await journal.LockAsync(c.Scope,ct);
        var r=await FileJournal.ReadAsync<RecycleRecord>(PathFor(c,id),ct);
        if(r is null)
        {
            var source=await access.ResolveAsync(c,request.locator,"files.delete",false,ct);
            if(source.Directory||source.Path.Length==0||source.Size is not long size||size<0||!NextcloudDav.IsPersonal(c.Account,source))
                throw new MarbException(409,"files_trash_file_only","Only a private personal file can be recycled.");
            var tag=FilesAccess.StrongTag(request.etag);
            if(FilesAccess.StrongTag(source.ETag).Tag!=tag.Tag)
                throw new MarbException(409,"files_version_conflict","File changed; refresh before recycling.");
            var parent=await dav.StatAsync(c.Account,DrivePath.Parent(source.Path),ct);
            await access.RequireAsync(c,"files.delete",parent,ct);
            r=new RecycleRecord(id,c.Scope,c.Binding,source.ProviderId,source.Path,parent.ProviderId,tag.ToString(),size,DateTimeOffset.UtcNow,"moving",fingerprint);
            await SaveAsync(c,r,ct);
        }
        if(r.Binding!=c.Binding||r.Scope!=c.Scope||r.RequestHash!=fingerprint)
            throw new MarbException(409,"files_idempotency_conflict","Recycle request differs from its saved intent.");
        if(r.Phase=="trashed"||r.Phase=="restored")return View(r);
        if(r.Phase!="moving")throw new MarbException(409,"files_trash_conflict","Recycle operation is not in a movable state.");
        var original=await OriginalAsync(c,r,ct);
        var recycled=await dav.StatRecycleAsync(c.Account,r.Id,ct);
        if(recycled is null)
        {
            if(original is null)throw new MarbException(409,"files_trash_conflict","Original and recycle entry are both missing.");
            Match(r,original);
            await access.RequireAsync(c,"files.delete",original,ct);
            await access.RevalidateAsync(c,"files.delete",ct);
            if(original.ETag!=r.OriginalTag)throw new MarbException(409,"files_version_conflict","Original changed.");
            await dav.EnsureRecycleAsync(c.Account,ct);
            // Suspend catalog reads before the irreversible path change.
            await assets.StateAsync(c,r.ProviderId,"trashed",ct);
            await dav.RecycleAsync(c.Account,r.OriginalPath,r.Id,FilesAccess.StrongTag(r.OriginalTag),ct);
            recycled=await dav.StatRecycleAsync(c.Account,r.Id,ct);
        }
        if(recycled is null)throw new MarbException(503,"files_trash_conflict","Recycle outcome needs reconciliation.");
        Match(r,recycled);
        if((await OriginalAsync(c,r,ct))?.ProviderId==r.ProviderId)
            throw new MarbException(409,"files_trash_conflict","Original still exists.");
        await assets.StateAsync(c,r.ProviderId,"trashed",ct);
        r=r with{Phase="trashed"};await SaveAsync(c,r,ct);return View(r);
    }

    public async Task<FileEntry> RestoreAsync(Guid id,CancellationToken ct)
    {
        var c=await access.GetAsync("files.restore",ct);
        await using var lease=await journal.LockAsync(c.Scope,ct);
        var r=await LoadAsync(c,id,ct);
        if(r.Phase=="restored")
        {
            var prior=await OriginalAsync(c,r,ct);
            if(prior is null)throw new MarbException(409,"files_trash_conflict","Restored file was moved; refresh.");
            Match(r,prior);return await access.CatalogEntryAsync(c,prior,ct);
        }
        if(r.Phase is not ("trashed" or "restoring"))
            throw new MarbException(409,"files_trash_conflict","Complete the recycle operation before restoring.");
        var parent=await dav.StatAsync(c.Account,DrivePath.Parent(r.OriginalPath),ct);
        if(parent.ProviderId!=r.ParentId||!parent.Directory||!NextcloudDav.IsPersonal(c.Account,parent))
            throw new MarbException(409,"files_parent_changed","Original folder changed; restore is blocked.");
        await access.RequireAsync(c,"files.create",parent,ct);
        var target=await OriginalAsync(c,r,ct);
        var recycled=await dav.StatRecycleAsync(c.Account,r.Id,ct);
        if(recycled is not null)
        {
            Match(r,recycled);
            if(target is not null)throw new MarbException(409,"files_name_conflict","Original filename is occupied.");
            await access.EnsureFreeNameAsync(c,parent.Path,DrivePath.Leaf(r.OriginalPath),ct);
            await access.RevalidateAsync(c,"files.restore",ct);
            r=r with{Phase="restoring"};await SaveAsync(c,r,ct);
            await dav.UnrecycleAsync(c.Account,r.Id,r.OriginalPath,FilesAccess.StrongTag(recycled.ETag),ct);
            target=await OriginalAsync(c,r,ct);
        }
        else if(r.Phase!="restoring")throw new MarbException(409,"files_trash_conflict","Recycle item missing.");
        if(target is null||await dav.StatRecycleAsync(c.Account,r.Id,ct) is not null)
            throw new MarbException(503,"files_trash_conflict","Restore outcome needs reconciliation.");
        Match(r,target);
        await assets.StateAsync(c,r.ProviderId,"available",ct);
        var result=await access.CatalogEntryAsync(c,target,ct);
        r=r with{Phase="restored",Restored=result};await SaveAsync(c,r,ct);return result;
    }

    public async Task<Page<TrashEntry>> ListAsync(string? token,int? requested,CancellationToken ct)
    {
        var c=await access.GetAsync("files.read",ct);
        int limit=requested??50;
        if(limit is <1 or >100)throw new MarbException(400,"files_invalid_limit","Limit must be 1–100.");
        Guid after=Guid.Empty;
        if(token is not null)
        {
            try
            {
                if(token.Length>4096)throw new CryptographicException();
                var state=JsonSerializer.Deserialize<Cursor>(cursor.Unprotect(token))??throw new JsonException();
                if(state.Scope!=c.Scope||state.Binding!=c.Binding)throw new CryptographicException();
                after=state.After;
            }
            catch(Exception e)when(e is CryptographicException or JsonException or FormatException)
            {throw new MarbException(400,"files_invalid_cursor","Invalid recycle cursor.");}
        }
        await using var lease=await journal.LockAsync(c.Scope,ct);
        var records=new List<RecycleRecord>();
        int count=0;
        foreach(var path in Directory.EnumerateFiles(journal.ScopeDirectory(c.Scope),"*.recycle.json",SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            if(++count>10000)throw new MarbException(413,"files_listing_limit","Recycle journal exceeds supported bounds.");
            var r=await FileJournal.ReadAsync<RecycleRecord>(path,ct);
            if(r is not null&&r.Scope==c.Scope&&r.Binding==c.Binding&&r.Phase!="restored"&&r.Id.CompareTo(after)>0)records.Add(r);
        }
        var page=records.OrderBy(r=>r.Id).Take(limit+1).ToArray();
        var items=page.Take(limit).Select(View).ToArray();
        return new Page<TrashEntry>(items,page.Length>limit?cursor.Protect(JsonSerializer.Serialize(new Cursor(c.Scope,c.Binding,items[^1].id))):null);
    }
}
