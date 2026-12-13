using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Marb.Contracts;
using Marb.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Marb.Modules.Files;

public sealed record NewFolder(string? folder,string name);
public sealed record MoveFile(string locator,string? folder,string name,string etag);
public sealed record CopyFile(string locator,string? folder,string name,string etag);
public sealed record SharedFileEntry(Guid assetId,Guid ownerId,string name,long sizeBytes,string? etag,DateTimeOffset? modifiedAt);
internal sealed record MutationReceipt(string Binding,string Fingerprint,FileEntry? Result);

public sealed class FilesModule : IMarbModule
{
    public string Id=>"files";
    public void RegisterServices(IServiceCollection services,IConfiguration configuration)
    {
        services.AddSingleton(new FilesConfiguration(configuration));
        // The accepted canonical host provisions the separate protected locator
        // ring. Do not create a default, ephemeral or unwrapped replacement here.
        if(!services.Any(d=>d.ServiceType==typeof(IDataProtectionProvider)))
            throw new InvalidOperationException("Files requires the host-protected locator key ring.");
        services.AddSingleton<FileJournal>();
        services.AddHttpClient<NextcloudDav>(client=>client.Timeout=TimeSpan.FromMinutes(10))
            .RemoveAllLoggers() // Provider URLs contain private file names.
            .ConfigurePrimaryHttpMessageHandler(()=>new SocketsHttpHandler
            {
                AllowAutoRedirect=false,UseCookies=false,UseProxy=false,
                AutomaticDecompression=DecompressionMethods.None,MaxConnectionsPerServer=8,
                ConnectTimeout=TimeSpan.FromSeconds(10),PooledConnectionLifetime=TimeSpan.FromMinutes(5)
            });
        services.AddScoped<FilesAccess>();
        services.AddScoped<FileAssets>();
        services.AddScoped<RecycleService>();
        services.AddScoped<VersionService>();
        services.AddScoped<UploadService>();
        services.AddScoped<DriveMutations>();
        services.AddTransient<IProviderHealth,FilesHealth>();
    }
    public void MapEndpoints(RouteGroupBuilder routes)
    {
        var group=routes.MapGroup("/files");
        group.AddEndpointFilter(async (context,next)=>
        {
            context.HttpContext.Response.Headers.CacheControl="private, no-store";
            return await next(context);
        });
        group.MapGet("",async (string? folder,string? cursor,int? limit,FilesAccess access,CancellationToken ct)=>
            await access.PageAsync(await access.GetAsync("files.read",ct),folder,null,cursor,limit,ct));
        group.MapGet("/search",async (string q,string? folder,string? cursor,int? limit,FilesAccess access,CancellationToken ct)=>
            await access.PageAsync(await access.GetAsync("files.read",ct),folder,q,cursor,limit,ct));
        group.MapGet("/content",DownloadAsync);
        group.MapGet("/item",async(string locator,FilesAccess access,CancellationToken ct)=>
        {
            var context=await access.GetAsync("files.read",ct);
            var item=await access.ResolveAsync(context,locator,"files.read",false,ct);
            return await access.CatalogEntryAsync(context,item,ct);
        });
        group.MapGet("/shared/{ownerId:guid}/{assetId:guid}",SharedMetadataAsync);
        group.MapGet("/shared/{ownerId:guid}/{assetId:guid}/content",SharedDownloadAsync);
        group.MapGet("/versions",async(string locator,VersionService service,CancellationToken ct)=>await service.ListAsync(locator,ct));
        group.MapPost("/versions/recover",async(RecoverVersion request,HttpContext http,VersionService service,CancellationToken ct)=>await service.RecoverAsync(request,Key(http),ct));
        group.MapGet("/trash",async(string? cursor,int? limit,RecycleService service,CancellationToken ct)=>await service.ListAsync(cursor,limit,ct));
        group.MapPost("/trash",async(TrashFile request,HttpContext http,RecycleService service,CancellationToken ct)=>await service.TrashAsync(request,Key(http),ct));
        group.MapPost("/trash/{id:guid}/restore",async(Guid id,RecycleService service,CancellationToken ct)=>await service.RestoreAsync(id,ct));
        group.MapPost("/folders",async (NewFolder body,HttpContext http,DriveMutations service,CancellationToken ct)=>
            await service.MkdirAsync(body,Key(http),ct));
        group.MapPost("/move",async (MoveFile body,HttpContext http,DriveMutations service,CancellationToken ct)=>
            await service.MoveAsync(body,Key(http),ct));
        group.MapPost("/copy",async (CopyFile body,HttpContext http,UploadService service,CancellationToken ct)=>
            await service.CopyAsync(body,Key(http),ct));
        group.MapGet("/uploads",async(string? cursor,int? limit,UploadService service,CancellationToken ct)=>await service.ListAsync(cursor,limit,ct));
        group.MapPost("/uploads",async (BeginUpload body,HttpContext http,UploadService service,CancellationToken ct)=>
            await service.BeginAsync(body,Key(http),ct));
        group.MapGet("/uploads/{id:guid}",async (Guid id,UploadService service,CancellationToken ct)=>await service.GetAsync(id,ct));
        group.MapPut("/uploads/{id:guid}",async (Guid id,HttpContext http,UploadService service,CancellationToken ct)=>
        {
            var offsetHeader=http.Request.Headers["Upload-Offset"];
            if(http.Request.ContentType!="application/octet-stream"||http.Request.ContentLength is not long length||
                offsetHeader.Count!=1||!long.TryParse(offsetHeader[0],NumberStyles.None,CultureInfo.InvariantCulture,out var offset))
                throw new MarbException(400,"files_chunk_headers","Content-Length, binary content type and Upload-Offset are required.");
            return await service.AppendAsync(id,offset,length,http.Request.Body,ct);
        }).WithMetadata(new MarbRequestBodyLimit(FilesConfiguration.ChunkBytes));
        group.MapPost("/uploads/{id:guid}/complete",async (Guid id,UploadService service,CancellationToken ct)=>await service.FinishAsync(id,ct));
        group.MapDelete("/uploads/{id:guid}",async (Guid id,UploadService service,CancellationToken ct)=>await service.CancelAsync(id,ct));
    }
    private static string Key(HttpContext http)=>http.Request.Headers["Idempotency-Key"].Count==1?
        http.Request.Headers["Idempotency-Key"].ToString():"";

    private static async Task<SharedFileEntry> SharedMetadataAsync(Guid ownerId,Guid assetId,FilesAccess access,CancellationToken ct)
    {
        var (c,item,asset)=await access.SharedAsync(ownerId,assetId,"files.read",ct);
        // No owner's locator can be replayed as a private-drive authority.
        return new SharedFileEntry(asset.Id,c.Scope.ScopeId,DrivePath.Leaf(item.Path),item.Size!.Value,item.ETag,item.Modified);
    }
    private static async Task SharedDownloadAsync(Guid ownerId,Guid assetId,HttpContext http,FilesAccess access,NextcloudDav dav,CancellationToken ct)
    {
        var (c,item,_)=await access.SharedAsync(ownerId,assetId,"files.download",ct);
        await StreamAsync(c,item,http,dav,token=>access.RevalidateSharedAsync(c,assetId,"files.download",token),ct);
    }
    private static async Task DownloadAsync(string locator,HttpContext http,FilesAccess access,NextcloudDav dav,CancellationToken ct)
    {
        var c=await access.GetAsync("files.read",ct);
        var item=await access.ResolveAsync(c,locator,"files.read",false,ct);
        await StreamAsync(c,item,http,dav,token=>access.RevalidateAsync(c,"files.read",token),ct);
    }
    private static async Task StreamAsync(DriveContext c,DavItem item,HttpContext http,NextcloudDav dav,Func<CancellationToken,Task> reauthorize,CancellationToken ct)
    {
        if(item.Directory)throw new MarbException(409,"files_not_file","Expected a file.");
        RangeHeaderValue? range=null;
        if(http.Request.Headers.TryGetValue("Range",out var raw))
        {
            if(raw.Count!=1||!RangeHeaderValue.TryParse(raw.ToString(),out range)||
                !range.Unit.Equals("bytes",StringComparison.OrdinalIgnoreCase)||range.Ranges.Count!=1)
                throw new MarbException(416,"files_range_invalid","Only one byte range is supported.");
        }
        var tag=FilesAccess.StrongTag(item.ETag);
        if(http.Request.Headers.TryGetValue("If-Match",out var clientTag)&&
            FilesAccess.StrongTag(clientTag.ToString()).Tag!=tag.Tag)
            throw new MarbException(409,"files_version_conflict","File changed; refresh it before downloading.");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromHours(1));
        ct=deadline.Token;
        using var response=await dav.OpenReadAsync(c.Account,item.Path,range,tag,ct);
        if(item.Size is not long size || size<0)throw new MarbException(503,"files_invalid_provider_response","File size unavailable.");
        ValidateDownload(response,range,tag,size);
        http.Response.Headers.CacheControl="private, no-store";
        http.Response.Headers["X-Content-Type-Options"]="nosniff";
        http.Response.Headers["Content-Security-Policy"]="default-src 'none'; sandbox";
        http.Response.Headers.ETag=tag.ToString();
        http.Response.Headers.AcceptRanges="bytes";
        http.Response.StatusCode=(int)response.StatusCode;
        if(response.Content.Headers.ContentRange is { } contentRange)
            http.Response.Headers.ContentRange=contentRange.ToString();
        if(response.StatusCode==HttpStatusCode.RequestedRangeNotSatisfiable)return;
        if(response.Content.Headers.ContentLength is long length)http.Response.ContentLength=length;
        http.Response.ContentType="application/octet-stream";
        http.Response.Headers.ContentDisposition="attachment; filename*=UTF-8''"+Uri.EscapeDataString(DrivePath.Leaf(item.Path));
        await using var input=await response.Content.ReadAsStreamAsync(ct);
        long expected=response.StatusCode==HttpStatusCode.PartialContent?
            response.Content.Headers.ContentRange!.To!.Value-response.Content.Headers.ContentRange.From!.Value+1:size;
        http.Response.ContentLength=expected;
        var buffer=new byte[128*1024];
        long sent=0,checkedAt=0;
        var clock=System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await reauthorize(ct);
            while(sent<expected)
            {
                var n=await input.ReadAsync(buffer.AsMemory(0,(int)Math.Min(buffer.Length,expected-sent)),ct);
                if(n==0)throw new IOException("Provider stream ended early.");
                if(sent-checkedAt>=1024*1024||clock.Elapsed>=TimeSpan.FromSeconds(2))
                {
                    await reauthorize(ct);checkedAt=sent;clock.Restart();
                }
                await http.Response.Body.WriteAsync(buffer.AsMemory(0,n),ct);sent+=n;
            }
            if(await input.ReadAsync(buffer.AsMemory(0,1),ct)!=0)throw new IOException("Provider stream exceeded expected length.");
        }
        catch when(http.Response.HasStarted){http.Abort();throw;}
        finally{System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer);}
    }

    public static void ValidateDownload(HttpResponseMessage response,RangeHeaderValue? range,EntityTagHeaderValue tag,long size)
    {
        static MarbException Invalid()=>new(503,"files_invalid_provider_response","Provider download metadata is inconsistent.");
        if(response.StatusCode==HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            if(range is null)throw Invalid();
            return;
        }
        if(response.Headers.ETag is not { IsWeak:false } returned || returned.Tag!=tag.Tag || response.Content.Headers.ContentEncoding.Count!=0)throw Invalid();
        if(range is null)
        {
            if(response.StatusCode!=HttpStatusCode.OK || response.Content.Headers.ContentLength is long length && length!=size)throw Invalid();
            return;
        }
        var part=range.Ranges.Single();
        if(size<=0||part.From is long start&&start>=size||part.From is null&&part.To is not >0)throw Invalid();
        var from=part.From??Math.Max(0,size-part.To!.Value);
        var to=part.From is null?size-1:Math.Min(part.To??size-1,size-1);
        var actual=response.Content.Headers.ContentRange;
        if(response.StatusCode!=HttpStatusCode.PartialContent||actual?.Unit!="bytes"||actual.From!=from||actual.To!=to||actual.Length!=size||
            response.Content.Headers.ContentLength is long count&&count!=to-from+1)throw Invalid();
    }
}

public sealed class DriveMutations(FilesAccess access,NextcloudDav dav,FileJournal journal)
{
    private static string Fingerprint<T>(T value)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(value)));
    private async Task<FileEntry> ExecuteAsync(DriveContext c,string key,string fingerprint,
        Func<Task<FileEntry>> operation,CancellationToken ct)
    {
        var path=journal.ReceiptPath(c.Scope,FileJournal.Key(c.Scope,key));
        var old=await FileJournal.ReadAsync<MutationReceipt>(path,ct);
        if(old is not null)
        {
            if(old.Binding!=c.Binding||old.Fingerprint!=fingerprint||old.Result is null)
                throw new MarbException(409,"files_mutation_conflict","Request differs or its earlier result is uncertain. Refresh before retrying.");
            var current=await access.ResolveAsync(c,old.Result.locator,"files.create",false,ct);
            return access.Entry(c,current);
        }
        await FileJournal.WriteAsync(path,new MutationReceipt(c.Binding,fingerprint,null),ct);
        var result=await operation();
        await FileJournal.WriteAsync(path,new MutationReceipt(c.Binding,fingerprint,result),ct);
        return result;
    }
    public async Task<FileEntry> MkdirAsync(NewFolder request,string key,CancellationToken ct)
    {
        var c=await access.GetAsync("files.create",ct);
        await using var lease=await journal.LockAsync(c.Scope,ct);
        var parent=await access.ResolveAsync(c,request.folder,"files.create",true,ct);
        if(!parent.Directory)throw new MarbException(409,"files_not_directory","Expected a folder.");
        var target=DrivePath.Child(parent.Path,request.name);
        return await ExecuteAsync(c,key,Fingerprint(new{kind="mkdir",parent.ProviderId,target}),async()=>
        {
            await access.EnsureFreeNameAsync(c,parent.Path,request.name,ct);
            await access.RevalidateAsync(c,"files.create",ct);
            await dav.MkdirAsync(c.Account,target,ct);
            var item=await dav.StatAsync(c.Account,target,ct);
            if(!item.Directory)throw new MarbException(503,"files_provider_error","Folder creation needs reconciliation.");
            return access.Entry(c,item);
        },ct);
    }
    public async Task<FileEntry> MoveAsync(MoveFile request,string key,CancellationToken ct)
    {
        var c=await access.GetAsync("files.update",ct);
        await using var lease=await journal.LockAsync(c.Scope,ct);
        // Check exact persisted request before resolving a potentially stale source locator.
        var fingerprint=Fingerprint(new{kind="move",request});
        var path=journal.ReceiptPath(c.Scope,FileJournal.Key(c.Scope,key));
        var old=await FileJournal.ReadAsync<MutationReceipt>(path,ct);
        if(old is not null)
        {
            if(old.Binding!=c.Binding||old.Fingerprint!=fingerprint||old.Result is null)
                throw new MarbException(409,"files_mutation_conflict","Request differs or its earlier result is uncertain. Refresh before retrying.");
            var current=await access.ResolveAsync(c,old.Result.locator,"files.update",false,ct);
            return access.Entry(c,current);
        }
        var source=await access.ResolveAsync(c,request.locator,"files.update",false,ct);
        var parent=await access.ResolveAsync(c,request.folder,"files.create",true,ct);
        if(source.Path.Length==0||!parent.Directory||parent.Path==source.Path||parent.Path.StartsWith(source.Path+"/",StringComparison.Ordinal))
            throw new MarbException(409,"files_move_conflict","Cannot move a folder into itself.");
        // Private home storage only; traverse all descendants before moving. No
        // blanket authority over mounted/shared descendants, no folder grants.
        if(source.Directory)
        {
            var pending=new Queue<DavItem>();pending.Enqueue(source);int count=0;
            while(pending.Count>0)
            {
                var directory=pending.Dequeue();
                foreach(var child in await dav.ListAsync(c.Account,directory.Path,ct))
                {
                    if(++count>10000||!NextcloudDav.IsPersonal(c.Account,child))
                        throw new MarbException(409,"files_folder_move_scope","Folder has unsupported or too many descendants.");
                    await access.RequireAsync(c,"files.update",child,ct);
                    if(child.Directory)pending.Enqueue(child);
                }
            }
        }
        var expected=FilesAccess.StrongTag(request.etag);
        if(FilesAccess.StrongTag(source.ETag).Tag!=expected.Tag)
            throw new MarbException(409,"files_version_conflict","File changed; refresh it before moving.");
        var target=DrivePath.Child(parent.Path,request.name);
        return await ExecuteAsync(c,key,fingerprint,async()=>
        {
            await access.EnsureFreeNameAsync(c,parent.Path,request.name,ct);
            await access.RevalidateAsync(c,"files.update",ct);
            await access.RequireAsync(c,"files.create",parent,ct);
            var fresh=await dav.StatAsync(c.Account,source.Path,ct);
            if(fresh.ProviderId!=source.ProviderId||fresh.ETag!=source.ETag||!NextcloudDav.IsPersonal(c.Account,fresh))
                throw new MarbException(409,"files_version_conflict","Source changed before move.");
            // SabreDAV's HTTP If-Match checks IFile, not a directory. Directory
            // moves are serialized under our exclusive per-scope writer lease.
            await dav.MoveAsync(c.Account,source.Path,target,source.Directory?null:expected,ct);
            var item=await dav.StatAsync(c.Account,target,ct);
            if(item.ProviderId!=source.ProviderId)throw new MarbException(503,"files_move_uncertain","Move needs reconciliation.");
            return await access.CatalogEntryAsync(c,item,ct);
        },ct);
    }
}

public sealed class FilesHealth(FilesConfiguration config,NextcloudDav dav,FileJournal journal):IProviderHealth
{
    public string CapabilityId=>"files";
    public async ValueTask<Capability> CheckAsync(CancellationToken ct)
    {
        if(config.BaseUri is null)return new(CapabilityId,CapabilityState.Unavailable,"files_provider_unavailable",NextcloudDav.Version);
        try
        {
            _=journal.Root();
            if(!await dav.IsCompatibleAsync(config.BaseUri,ct))return new(CapabilityId,CapabilityState.Unavailable,"files_provider_version",NextcloudDav.Version);
            return new(CapabilityId,CapabilityState.Degraded,"files_partial_features",NextcloudDav.Version);
        }
        catch(Exception e) when(e is MarbException or IOException or UnauthorizedAccessException or JsonException)
        {return new(CapabilityId,CapabilityState.Unavailable,"files_provider_unavailable",NextcloudDav.Version);}
    }
}
