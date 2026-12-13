using System.Security.Cryptography;
using System.Text.Json;
using Marb.Contracts;
using Marb.Modules.Quotas;
using Microsoft.AspNetCore.DataProtection;

namespace Marb.Modules.Files;

public sealed record BeginUpload(string? folder,string name,long SizeBytes,string sha256);
public sealed record UploadStatus(Guid id,long sizeBytes,long receivedBytes,int chunkBytes,string state,FileEntry? file);
public sealed record UploadRecoveryEntry(Guid id,string name,long sizeBytes,long receivedBytes,string state,
    DateTimeOffset? expiresAt,bool canCancel,bool requiresReconciliation);
internal sealed record UploadCursor(OwnerScope Scope,string Binding,Guid After);
internal sealed record UploadRecord(Guid Id,OwnerScope Scope,string Binding,string Key,string ParentPath,string ParentId,string Name,long Size,
    string Sha256,long Received,string Phase,Guid? OriginalReservation,Guid? TemporaryReservation,
    DateTimeOffset? Expires,string? StageId,string? StageTag,Guid? CatalogId,FileEntry? Result,
    bool? OriginalAttempted=null,bool? TemporaryAttempted=null,bool? StageAttempted=null);

/// <summary>Resumable append-only gateway upload. No overwrite. All state transitions
/// persist before an irreversible provider effect; a lost response is reconciled on retry.</summary>
public sealed class UploadService(FilesConfiguration config,FileJournal journal,FilesAccess access,NextcloudDav dav,
    IQuotaReservations quotas,IAssetCatalog catalog,QuotaLedger quotaLedger,FileAssets assets,IDataProtectionProvider protection)
{
    private readonly IDataProtector uploadCursors=protection.CreateProtector("Marb.Files.UploadCursor.v1");
    private static readonly TimeSpan Lifetime=TimeSpan.FromHours(24);
    private static readonly SemaphoreSlim FinishSlots=new(4);
    private static readonly SemaphoreSlim AppendSlots=new(8);
    private static readonly SemaphoreSlim CopySlots=new(2);
    private string Metadata(DriveContext c,Guid id)=>journal.UploadPath(c.Scope,id,".json");
    private string Bytes(DriveContext c,Guid id)=>journal.UploadPath(c.Scope,id,".data");
    private static UploadStatus View(UploadRecord r)=>new(r.Id,r.Size,r.Received,FilesConfiguration.ChunkBytes,r.Phase,r.Result);
    private static string Target(UploadRecord r)=>DrivePath.Child(r.ParentPath,r.Name);
    private async Task<UploadRecord> LoadAsync(DriveContext c,Guid id,CancellationToken ct)
    {
        var r=await FileJournal.ReadAsync<UploadRecord>(Metadata(c,id),ct);
        if(r is null||r.Scope!=c.Scope||r.Id!=id)throw new MarbException(404,"files_upload_not_found","Upload not found.");
        if(r.Binding!=c.Binding)throw new MarbException(409,"files_binding_changed","Upload belongs to a different provider binding; reconciliation required.");
        if(r.Received<0||r.Received>r.Size||r.Size<0||r.Size>FilesConfiguration.HardMaximumBytes)
            throw new MarbException(503,"files_journal_invalid","Upload state needs repair.");
        return r;
    }
    private Task SaveAsync(DriveContext c,UploadRecord r,CancellationToken ct)=>FileJournal.WriteAsync(Metadata(c,r.Id),r,ct);
    private async Task<DavItem> ParentAsync(DriveContext c,UploadRecord r,CancellationToken ct)
    {
        var parent=await dav.StatAsync(c.Account,r.ParentPath,ct);
        if(!parent.Directory||parent.ProviderId!=r.ParentId||!NextcloudDav.IsPersonal(c.Account,parent))
            throw new MarbException(409,"files_parent_changed","Destination folder changed.");
        await access.RequireAsync(c,"files.create",parent,ct);
        return parent;
    }
    private async Task RequirePendingAsync(DriveContext c,UploadRecord r,CancellationToken ct)
    {
        if(r.OriginalReservation is not Guid original||r.TemporaryReservation is not Guid temporary)
            throw new MarbException(409,"files_reservation_invalid","Upload reservations are missing.");
        var a=await quotaLedger.EnsurePendingAsync(c.Scope,original,ct);
        var b=await quotaLedger.EnsurePendingAsync(c.Scope,temporary,ct);
        if(a.Class!=StorageClass.Original||b.Class!=StorageClass.Temporary||a.Bytes<r.Size||b.Bytes<r.Size)
            throw new MarbException(409,"files_reservation_invalid","Upload reservations do not match.");
    }
    private static void CheckReceiving(UploadRecord r)
    {
        if(r.Phase!="receiving")throw new MarbException(409,"files_upload_state","Upload is not accepting bytes.");
        if(r.Expires is null||r.Expires<=DateTimeOffset.UtcNow)
            throw new MarbException(409,"files_upload_expired","Upload reservation expired. Cancel it and start again.");
    }
    private static string Hash(string? value)
    {
        if(value is null||value.Length!=64||!value.All(Uri.IsHexDigit))
            throw new MarbException(400,"files_hash_required","A SHA-256 hexadecimal checksum is required.");
        return value.ToLowerInvariant();
    }
    private static async Task<string> ReadHashAsync(Stream stream,long expected,CancellationToken ct)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer=new byte[128*1024];
        long total=0;
        while(true)
        {
            int n=await stream.ReadAsync(buffer,ct);
            if(n==0)break;
            total=checked(total+n);
            if(total>expected)throw new MarbException(409,"files_length_mismatch","File length differs from the upload.");
            hash.AppendData(buffer,0,n);
        }
        if(total!=expected)throw new MarbException(409,"files_length_mismatch","File length differs from the upload.");
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    public async Task<UploadStatus> BeginAsync(BeginUpload request,string key,CancellationToken ct)
    {
        var c=await access.GetAsync("files.create",ct);
        if(request.SizeBytes<0||request.SizeBytes>config.MaximumBytes)
            throw new MarbException(413,"files_too_large","Upload exceeds the configured limit.");
        var name=DrivePath.Name(request.name);
        var hash=Hash(request.sha256);
        var keyHash=FileJournal.Key(c.Scope,key);
        var id=FileJournal.UploadId(keyHash);
        await using var lease=await journal.LockAsync(c.Scope,ct);
        var parent=await access.ResolveAsync(c,request.folder,"files.create",true,ct);
        if(!parent.Directory)throw new MarbException(409,"files_not_directory","Expected a folder.");
        var old=await FileJournal.ReadAsync<UploadRecord>(Metadata(c,id),ct);
        if(old is not null && (old.Key!=keyHash||old.Scope!=c.Scope||old.Binding!=c.Binding||old.ParentId!=parent.ProviderId||
            old.Name!=name||old.Size!=request.SizeBytes||old.Sha256!=hash))
            throw new MarbException(409,"files_idempotency_conflict","Idempotency key was used for a different upload.");
        if(old is not null && old.Phase!="starting")return View(old);
        await access.EnsureFreeNameAsync(c,parent.Path,name,ct);
        var r=old??new UploadRecord(id,c.Scope,c.Binding,keyHash,parent.Path,parent.ProviderId,name,request.SizeBytes,hash,0,
            "starting",null,null,null,null,null,null,null,false,false,false);
        // Persist before each external reservation call. A missing receipt after
        // interruption is unknown, not evidence of zero reserved bytes.
        r=r with{OriginalAttempted=true};
        await SaveAsync(c,r,ct);
        long reserve=r.Size; // Lane 08 accepts zero-byte reservations.
        var original=await quotas.ReserveAsync(new ReservationRequest(c.Scope,reserve,StorageClass.Original,
            "files-original-"+keyHash,Lifetime),ct);
        if(original.Scope!=c.Scope||original.State!=ReservationState.Pending||original.Bytes!=reserve||original.Class!=StorageClass.Original||original.IdempotencyKey!="files-original-"+keyHash||(r.OriginalReservation is Guid savedOriginal&&savedOriginal!=original.Id))
            throw new MarbException(409,"files_reservation_invalid","Original storage reservation is not pending.");
        r=r with{OriginalReservation=original.Id,Expires=original.ExpiresAt,TemporaryAttempted=true};
        await SaveAsync(c,r,ct);
        var temporary=await quotas.ReserveAsync(new ReservationRequest(c.Scope,reserve,StorageClass.Temporary,
            "files-temp-"+keyHash,Lifetime),ct);
        if(temporary.Scope!=c.Scope||temporary.State!=ReservationState.Pending||temporary.Bytes!=reserve||temporary.Class!=StorageClass.Temporary||temporary.IdempotencyKey!="files-temp-"+keyHash||(r.TemporaryReservation is Guid savedTemporary&&savedTemporary!=temporary.Id))
            throw new MarbException(409,"files_reservation_invalid","Temporary storage reservation is not pending.");
        r=r with{TemporaryReservation=temporary.Id,Expires=original.ExpiresAt<temporary.ExpiresAt?original.ExpiresAt:temporary.ExpiresAt};
        await SaveAsync(c,r,ct);
        await using(var stream=FileJournal.OpenBytes(Bytes(c,id),FileMode.OpenOrCreate,FileAccess.ReadWrite))
        {
            if(stream.Length!=0)throw new MarbException(503,"files_journal_invalid","Unexpected upload bytes.");
        }
        // Only newly created journals prove no provider write has begun.
        r=r with{Phase="receiving",StageAttempted=r.StageAttempted??(old is null?false:null)};
        await SaveAsync(c,r,ct);
        return View(r);
    }

    public async Task<UploadStatus> GetAsync(Guid id,CancellationToken ct)
    {
        var c=await access.GetAsync("files.create",ct);
        await using var lease=await journal.LockAsync(c.Scope,ct);
        var r=await LoadAsync(c,id,ct);
        await ParentAsync(c,r,ct);
        return View(r);
    }

    public async Task<UploadStatus> AppendAsync(Guid id,long offset,long length,Stream source,CancellationToken ct)
    {
        if(offset<0||length<1||length>FilesConfiguration.ChunkBytes)
            throw new MarbException(413,"files_chunk_limit","Invalid chunk size or offset.");
        if(!await AppendSlots.WaitAsync(TimeSpan.FromSeconds(2),ct))
            throw new MarbException(429,"files_transfer_busy","File transfer capacity is busy.");
        try
        {
        var c=await access.GetAsync("files.create",ct);
        await using var lease=await journal.LockAsync(c.Scope,ct);
        var r=await LoadAsync(c,id,ct);
        await ParentAsync(c,r,ct);
        CheckReceiving(r);
        if(offset>r.Received||length>r.Size-offset||offset<r.Received&&length>r.Received-offset)
            throw new MarbException(409,"files_offset_conflict","Chunk offset conflicts with durable upload state.");
        // Read exactly one bounded chunk before touching the durable file.
        var chunk=new byte[(int)length];
        if(await source.ReadAtLeastAsync(chunk,chunk.Length,false,ct)!=chunk.Length||await source.ReadAsync(new byte[1],ct)!=0)
            throw new MarbException(400,"files_chunk_length","Chunk length does not match Content-Length.");
        await using var stream=FileJournal.OpenBytes(Bytes(c,id),FileMode.Open,FileAccess.ReadWrite);
        if(stream.Length<r.Received)throw new MarbException(503,"files_journal_invalid","Upload spool is incomplete.");
        if(stream.Length>r.Received){stream.SetLength(r.Received);stream.Flush(true);}
        stream.Position=offset;
        if(offset<r.Received)
        {
            var existing=new byte[chunk.Length];
            if(await stream.ReadAtLeastAsync(existing,existing.Length,false,ct)!=existing.Length||
                !CryptographicOperations.FixedTimeEquals(existing,chunk))
                throw new MarbException(409,"files_chunk_conflict","Retried bytes differ from the saved chunk.");
            return View(r);
        }
        await access.RevalidateAsync(c,"files.create",ct);
        await RequirePendingAsync(c,r,ct);
        await stream.WriteAsync(chunk,ct);
        await stream.FlushAsync(ct);
        stream.Flush(true);
        r=r with{Received=r.Received+length};
        await SaveAsync(c,r,ct);
        return View(r);
        }
        finally{AppendSlots.Release();}
    }

    private async Task<DavItem?> FindTargetAsync(DriveContext c,UploadRecord r,CancellationToken ct)
    {
        try{return await dav.StatAsync(c.Account,Target(r),ct);}
        catch(MarbException e) when(e.Status==404){return null;}
    }
    private static void VerifyHash(string observed,string expected)
    {
        if(!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(observed),Convert.FromHexString(expected)))
            throw new MarbException(409,"files_checksum_mismatch","Uploaded file checksum does not match.");
    }
    public async Task<UploadStatus> FinishAsync(Guid id,CancellationToken ct)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromHours(1));
        ct=deadline.Token;
        var c=await access.GetAsync("files.create",ct);
        if(!await FinishSlots.WaitAsync(TimeSpan.FromSeconds(2),ct))
            throw new MarbException(429,"files_transfer_busy","File transfer capacity is busy.");
        try
        {
            await using var lease=await journal.LockAsync(c.Scope,ct);
            var r=await LoadAsync(c,id,ct);
            await ParentAsync(c,r,ct);
            if(r.Phase=="complete")
            {
                if(r.CatalogId is Guid existingId&&r.StageId is not null)await assets.RememberAsync(c,r.StageId,existingId,ct);
                return View(r with{Result=r.Result is null?null:r.Result with{assetId=r.CatalogId}});
            }
            if(r.Phase is "cancelled" or "starting" or "cancelling")
                throw new MarbException(409,"files_upload_state","Upload cannot be finalized.");
            if(r.Received!=r.Size||r.OriginalReservation is null||r.TemporaryReservation is null)
                throw new MarbException(409,"files_upload_incomplete","Upload is incomplete.");
            if(r.Phase=="receiving")
            {
                CheckReceiving(r);
                if(r.Expires<DateTimeOffset.UtcNow.AddMinutes(10))
                    throw new MarbException(409,"files_upload_expiring","Upload is too close to reservation expiry.");
                await access.EnsureFreeNameAsync(c,r.ParentPath,r.Name,ct);
                await using var stream=FileJournal.OpenBytes(Bytes(c,id),FileMode.Open,FileAccess.Read);
                VerifyHash(await ReadHashAsync(stream,r.Size,ct),r.Sha256);
                await access.RevalidateAsync(c,"files.create",ct);
                await dav.EnsureStageAsync(c.Account,ct);
                var stage=await dav.StatStageAsync(c.Account,id,ct);
                if(stage is null)
                {
                    if(r.StageAttempted!=false)
                        throw new MarbException(409,"files_stage_reconcile_required","A previous provider write may still be unresolved. No new provider write was started.");
                    await access.RevalidateAsync(c,"files.create",ct);
                    await RequirePendingAsync(c,r,ct);
                    r=r with{StageAttempted=true};
                    await SaveAsync(c,r,ct);
                    stream.Position=0;
                    await dav.PutStageAsync(c.Account,id,stream,r.Size,ct);
                    stage=await dav.StatStageAsync(c.Account,id,ct)??throw new MarbException(503,"files_stage_missing","Provider staging file is missing.");
                }
                if(stage.Size!=r.Size)throw new MarbException(409,"files_length_mismatch","Provider staging size differs.");
                var tag=FilesAccess.StrongTag(stage.ETag);
                using(var response=await dav.ReadStageAsync(c.Account,id,tag,ct))
                await using(var read=await response.Content.ReadAsStreamAsync(ct))
                    VerifyHash(await ReadHashAsync(read,r.Size,ct),r.Sha256);
                r=r with{Phase="staged",StageId=stage.ProviderId,StageTag=stage.ETag,StageAttempted=true};
                await SaveAsync(c,r,ct);
            }
            if(r.Phase=="staged")
            {
                // Commit the verified staged bytes before making them visible. A later
                // MOVE failure retains the charged staged object for retry/reconciliation.
                await access.EnsureFreeNameAsync(c,r.ParentPath,r.Name,ct);
                await RequirePendingAsync(c,r,ct);
                if(r.Expires is null||r.Expires<DateTimeOffset.UtcNow.AddMinutes(2))
                    throw new MarbException(409,"files_upload_expired","Upload reservation expired before charging. Cancel the staged upload.");
                await access.RevalidateAsync(c,"files.create",ct);
                await ParentAsync(c,r,ct);
                r=r with{Phase="charging"};
                await SaveAsync(c,r,ct);
            }
            if(r.Phase=="charging")
            {
                await access.RevalidateAsync(c,"files.create",ct);
                var charge=await quotas.CommitAsync(c.Scope,r.OriginalReservation!.Value,r.Size,ct);
                if(charge.State!=ReservationState.Committed||charge.Scope!=c.Scope)
                    throw new MarbException(503,"files_reservation_invalid","Original storage accounting needs reconciliation.");
                r=r with{Phase="charged"};
                await SaveAsync(c,r,ct);
            }
            if(r.Phase=="charged")
            {
                var target=await FindTargetAsync(c,r,ct);
                if(target is null)
                {
                    await access.EnsureFreeNameAsync(c,r.ParentPath,r.Name,ct);
                    var stage=await dav.StatStageAsync(c.Account,id,ct);
                    if(stage is null||stage.ProviderId!=r.StageId||stage.ETag!=r.StageTag)
                        throw new MarbException(503,"files_stage_changed","Provider staging state needs reconciliation.");
                    await access.RevalidateAsync(c,"files.create",ct);
                    await ParentAsync(c,r,ct);
                    await dav.PublishStageAsync(c.Account,id,Target(r),FilesAccess.StrongTag(r.StageTag),ct);
                    target=await FindTargetAsync(c,r,ct);
                }
                // On lost MOVE response, never trust existence alone. Require the
                // same provider file identity and no remaining staging object.
                if(target is null||target.ProviderId!=r.StageId||target.Size!=r.Size||!NextcloudDav.IsPersonal(c.Account,target)||
                    await dav.StatStageAsync(c.Account,id,ct) is not null)
                    throw new MarbException(409,"files_publish_conflict","Publication conflicts with existing data.");
                using(var response=await dav.OpenReadAsync(c.Account,target.Path,null,FilesAccess.StrongTag(target.ETag),ct))
                await using(var read=await response.Content.ReadAsStreamAsync(ct))
                    VerifyHash(await ReadHashAsync(read,r.Size,ct),r.Sha256);
                r=r with{Phase="published",Result=access.Entry(c,target)};
                await SaveAsync(c,r,ct);
            }
            if(r.Phase=="published")
            {
                var target=await FindTargetAsync(c,r,ct);
                if(target is null||target.ProviderId!=r.StageId||target.Size!=r.Size||target.ETag!=r.Result?.etag)
                    throw new MarbException(503,"files_publish_changed","Published file needs reconciliation.");
                var asset=await catalog.RegisterAsync(new AssetRegistration(c.Scope,"file","nextcloud",c.Binding+":"+target.ProviderId,
                    r.Size,"available",r.Sha256),ct);
                await assets.RememberAsync(c,target.ProviderId,asset.Id,ct);
                r=r with{Phase="catalogued",CatalogId=asset.Id,Result=access.Entry(c,target) with{assetId=asset.Id}};
                await SaveAsync(c,r,ct);
            }
            if(r.Phase=="catalogued")
            {
                FileJournal.DeleteBytes(Bytes(c,id));
                var released=await quotas.ReleaseAsync(c.Scope,r.TemporaryReservation!.Value,ct);
                if(released.State is not (ReservationState.Released or ReservationState.Expired))
                    throw new MarbException(503,"files_reservation_invalid","Temporary storage accounting needs reconciliation.");
                r=r with{Phase="complete"};
                await SaveAsync(c,r,ct);
            }
            if(r.Phase!="complete")throw new MarbException(503,"files_upload_state","Upload needs reconciliation.");
            return View(r);
        }
        finally{FinishSlots.Release();}
    }

    // Copy uses the same quota and publication transaction as an upload. No unaccounted
    // provider COPY, no overwrite, no recursive copies, and no new quota ledger.
    public async Task<UploadStatus> CopyAsync(CopyFile request,string key,CancellationToken ct)
    {
        if(!await CopySlots.WaitAsync(TimeSpan.FromSeconds(2),ct))
            throw new MarbException(429,"files_transfer_busy","File transfer capacity is busy.");
        try
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromHours(1));
            ct=deadline.Token;
            var c=await access.GetAsync("files.copy",ct);
            var source=await access.ResolveAsync(c,request.locator,"files.copy",false,ct);
            await access.RequireAsync(c,"files.read",source,ct);
            var parent=await access.ResolveAsync(c,request.folder,"files.create",true,ct);
            if(!parent.Directory||source.Directory||source.Size is not long length||length<0)
                throw new MarbException(409,"files_not_file","Only a single file can be copied.");
            if(length>config.MaximumBytes)throw new MarbException(413,"files_too_large","Copy exceeds the configured limit.");
            var tag=FilesAccess.StrongTag(request.etag);
            if(FilesAccess.StrongTag(source.ETag).Tag!=tag.Tag)
                throw new MarbException(409,"files_version_conflict","File changed; refresh it before copying.");
            string hash;
            using(var response=await dav.OpenReadAsync(c.Account,source.Path,null,tag,ct))
            {
                FilesModule.ValidateDownload(response,null,tag,length);
                await using var read=await response.Content.ReadAsStreamAsync(ct);
                hash=await ReadHashAsync(read,length,ct);
            }
            var copyKey="copy-"+FileJournal.Key(c.Scope,key);
            await access.RevalidateAsync(c,"files.copy",ct);
            var status=await BeginAsync(new BeginUpload(request.folder,request.name,length,hash),copyKey,ct);
            if(status.state=="complete")return status;
            if(status.state=="receiving"&&status.receivedBytes<length)
            {
                var offset=status.receivedBytes;
                var range=offset==0?null:new System.Net.Http.Headers.RangeHeaderValue(offset,null);
                using var response=await dav.OpenReadAsync(c.Account,source.Path,range,tag,ct);
                FilesModule.ValidateDownload(response,range,tag,length);
                await using var read=await response.Content.ReadAsStreamAsync(ct);
                var buffer=new byte[FilesConfiguration.ChunkBytes];
                while(offset<length)
                {
                    var count=(int)Math.Min(buffer.Length,length-offset);
                    if(await read.ReadAtLeastAsync(buffer.AsMemory(0,count),count,false,ct)!=count)
                        throw new MarbException(409,"files_length_mismatch","Source file changed during copy.");
                    await access.RevalidateAsync(c,"files.copy",ct);
                    using var chunk=new MemoryStream(buffer,0,count,false);
                    status=await AppendAsync(status.id,offset,count,chunk,ct);
                    offset+=count;
                    if(status.receivedBytes!=offset)
                        throw new MarbException(409,"files_offset_conflict","Concurrent copy changed upload state.");
                }
                if(await read.ReadAsync(buffer.AsMemory(0,1),ct)!=0)
                    throw new MarbException(409,"files_length_mismatch","Source file changed during copy.");
            }
            await access.RevalidateAsync(c,"files.copy",ct);
            return await FinishAsync(status.id,ct);
        }
        finally{CopySlots.Release();}
    }

    public async Task<Page<UploadRecoveryEntry>> ListAsync(string? token,int? requested,CancellationToken ct)
    {
        var c=await access.GetAsync("files.create",ct);
        int limit=requested??50;
        if(limit is <1 or >100)throw new MarbException(400,"files_invalid_limit","Limit must be 1–100.");
        Guid after=Guid.Empty;
        if(token is not null)
        {
            try
            {
                if(token.Length>4096)throw new CryptographicException();
                var state=JsonSerializer.Deserialize<UploadCursor>(uploadCursors.Unprotect(token))??throw new JsonException();
                if(state.Scope!=c.Scope||state.Binding!=c.Binding)throw new CryptographicException();
                after=state.After;
            }
            catch(Exception e) when(e is CryptographicException or JsonException or FormatException)
            {throw new MarbException(400,"files_invalid_cursor","Invalid upload cursor.");}
        }
        await using var lease=await journal.LockAsync(c.Scope,ct);
        var entries=new List<UploadRecoveryEntry>();
        int count=0;
        foreach(var path in Directory.EnumerateFiles(journal.ScopeDirectory(c.Scope),"*.json",SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            if(++count>20000)throw new MarbException(413,"files_listing_limit","Transfer journal exceeds supported bounds.");
            if(!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path),"N",out var id))continue;
            var record=await FileJournal.ReadAsync<UploadRecord>(path,ct);
            if(record is null||record.Scope!=c.Scope||record.Id!=id||record.Binding!=c.Binding||record.Phase is "complete" or "cancelled"||id.CompareTo(after)<=0)continue;
            var canCancel=UploadRecoveryPolicy.CanCancel(record.Phase,record.OriginalReservation,record.TemporaryReservation,
                record.OriginalAttempted,record.TemporaryAttempted,record.StageAttempted,record.StageId,record.StageTag);
            var needsReconciliation=(!canCancel&&record.Phase is "starting" or "receiving" or "staged" or "cancelling")
                ||record.Phase is "charging" or "charged" or "published" or "catalogued";
            entries.Add(new UploadRecoveryEntry(record.Id,record.Name,record.Size,record.Received,record.Phase,
                record.Expires,canCancel,needsReconciliation));
        }
        var page=entries.OrderBy(x=>x.id).Take(limit+1).ToArray();
        var items=page.Take(limit).ToArray();
        return new Page<UploadRecoveryEntry>(items,page.Length>limit?
            uploadCursors.Protect(JsonSerializer.Serialize(new UploadCursor(c.Scope,c.Binding,items[^1].id))):null);
    }

    public async Task<UploadStatus> CancelAsync(Guid id,CancellationToken ct)
    {
        var c=await access.GetAsync("files.create",ct);
        await using var lease=await journal.LockAsync(c.Scope,ct);
        var r=await LoadAsync(c,id,ct);
        // The transfer belongs to the private scope, not to a surviving folder.
        // Cancellation must still be possible if the destination was moved.
        if(r.Phase=="cancelled")return View(r);
        await access.RevalidateAsync(c,"files.create",ct);
        if(!UploadRecoveryPolicy.CanCancel(r.Phase,r.OriginalReservation,r.TemporaryReservation,
            r.OriginalAttempted,r.TemporaryAttempted,r.StageAttempted,r.StageId,r.StageTag))
            throw new MarbException(409,"files_reconcile_required","Quota or provider write outcome is unresolved. No reservation was released.");
        r=r with{Phase="cancelling"};
        await SaveAsync(c,r,ct);
        var stage=await dav.StatStageAsync(c.Account,id,ct);
        if(stage is not null)
        {
            // Only this upload's generated stage, never a user path. If we have
            // already persisted an identity, refuse to delete a replaced object.
            if(r.StageId is null||r.StageTag is null||r.StageId!=stage.ProviderId||r.StageTag!=stage.ETag)
                throw new MarbException(409,"files_stage_reconcile_required","Provider staging cleanup requires reconciliation.");
            await access.RevalidateAsync(c,"files.create",ct);
            await dav.DeleteStageAsync(c.Account,id,FilesAccess.StrongTag(stage.ETag),ct);
        }
        FileJournal.DeleteBytes(Bytes(c,id));
        if(r.OriginalReservation is Guid original)
        {
            var result=await quotas.ReleaseAsync(c.Scope,original,ct);
            if(result.Scope!=c.Scope||result.State!=ReservationState.Released)
                throw new MarbException(503,"files_reservation_invalid","Original reservation needs reconciliation.");
        }
        if(r.TemporaryReservation is Guid temporary)
        {
            var result=await quotas.ReleaseAsync(c.Scope,temporary,ct);
            if(result.Scope!=c.Scope||result.State!=ReservationState.Released)
                throw new MarbException(503,"files_reservation_invalid","Temporary reservation needs reconciliation.");
        }
        r=r with{Phase="cancelled"};
        await SaveAsync(c,r,ct);
        return View(r);
    }
}
