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
internal sealed record MutationReceipt(string Fingerprint,FileEntry? Result);

public sealed class FilesModule : IMarbModule
{
    public string Id=>"files";
    public void RegisterServices(IServiceCollection services,IConfiguration configuration)
    {
        services.AddSingleton(new FilesConfiguration(configuration));
        // Core/host must persist and protect this shared key ring; no separate auth system.
        services.AddDataProtection();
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
        services.AddScoped<UploadService>();
        services.AddScoped<DriveMutations>();
        services.AddTransient<IProviderHealth,FilesHealth>();
    }
    public void MapEndpoints(RouteGroupBuilder routes)
    {
        var group=routes.MapGroup("/files");
        group.MapGet("",async (string? folder,string? cursor,int? limit,FilesAccess access,CancellationToken ct)=>
            await access.PageAsync(await access.GetAsync("files.read",ct),folder,null,cursor,limit,ct));
        group.MapGet("/search",async (string q,string? folder,string? cursor,int? limit,FilesAccess access,CancellationToken ct)=>
            await access.PageAsync(await access.GetAsync("files.read",ct),folder,q,cursor,limit,ct));
        group.MapGet("/content",DownloadAsync);
        group.MapPost("/folders",async (NewFolder body,HttpContext http,DriveMutations service,CancellationToken ct)=>
            await service.MkdirAsync(body,Key(http),ct));
        group.MapPost("/move",async (MoveFile body,HttpContext http,DriveMutations service,CancellationToken ct)=>
            await service.MoveAsync(body,Key(http),ct));
        group.MapPost("/uploads",async (BeginUpload body,HttpContext http,UploadService service,CancellationToken ct)=>
            await service.BeginAsync(body,Key(http),ct));
        group.MapGet("/uploads/{id:guid}",async (Guid id,UploadService service,CancellationToken ct)=>await service.GetAsync(id,ct));
        group.MapPut("/uploads/{id:guid}",async (Guid id,HttpContext http,UploadService service,CancellationToken ct)=>
        {
            if(http.Request.ContentType!="application/octet-stream"||http.Request.ContentLength is not long length||
                !long.TryParse(http.Request.Headers["Upload-Offset"],out var offset))
                throw new MarbException(400,"files_chunk_headers","Content-Length, binary content type and Upload-Offset are required.");
            return await service.AppendAsync(id,offset,length,http.Request.Body,ct);
        });
        group.MapPost("/uploads/{id:guid}/complete",async (Guid id,UploadService service,CancellationToken ct)=>await service.FinishAsync(id,ct));
        group.MapDelete("/uploads/{id:guid}",async (Guid id,UploadService service,CancellationToken ct)=>await service.CancelAsync(id,ct));
    }
    private static string Key(HttpContext http)=>http.Request.Headers["Idempotency-Key"].Count==1?
        http.Request.Headers["Idempotency-Key"].ToString():"";

    private static async Task DownloadAsync(string locator,HttpContext http,FilesAccess access,NextcloudDav dav,CancellationToken ct)
    {
        var c=await access.GetAsync("files.read",ct);
        var item=await access.ResolveAsync(c,locator,"files.read",false,ct);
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
        using var response=await dav.OpenReadAsync(c.Account,item.Path,range,tag,ct);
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
        await input.CopyToAsync(http.Response.Body,128*1024,ct);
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
            if(old.Fingerprint!=fingerprint||old.Result is null)
                throw new MarbException(409,"files_mutation_conflict","Request differs or its earlier result is uncertain. Refresh before retrying.");
            return old.Result;
        }
        await FileJournal.WriteAsync(path,new MutationReceipt(fingerprint,null),ct);
        var result=await operation();
        await FileJournal.WriteAsync(path,new MutationReceipt(fingerprint,result),ct);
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
            if(old.Fingerprint!=fingerprint||old.Result is null)
                throw new MarbException(409,"files_mutation_conflict","Request differs or its earlier result is uncertain. Refresh before retrying.");
            var current=await access.ResolveAsync(c,old.Result.locator,"files.update",false,ct);
            return access.Entry(c,current);
        }
        var source=await access.ResolveAsync(c,request.locator,"files.update",false,ct);
        var parent=await access.ResolveAsync(c,request.folder,"files.create",true,ct);
        if(source.Path.Length==0||!parent.Directory||parent.Path==source.Path||parent.Path.StartsWith(source.Path+"/",StringComparison.Ordinal))
            throw new MarbException(409,"files_move_conflict","Cannot move a folder into itself.");
        // Folder move changes descendant paths. Do not authorize only the parent while
        // descendant ACL semantics remain unspecified; file rename/move is supported.
        if(source.Directory)throw new MarbException(409,"files_folder_move_pending","Folder move is not qualified yet.");
        var expected=FilesAccess.StrongTag(request.etag);
        if(FilesAccess.StrongTag(source.ETag).Tag!=expected.Tag)
            throw new MarbException(409,"files_version_conflict","File changed; refresh it before moving.");
        var target=DrivePath.Child(parent.Path,request.name);
        return await ExecuteAsync(c,key,fingerprint,async()=>
        {
            await access.EnsureFreeNameAsync(c,parent.Path,request.name,ct);
            await access.RevalidateAsync(c,"files.update",ct);
            await access.RequireAsync(c,"files.create",parent,ct);
            await dav.MoveAsync(c.Account,source.Path,target,expected,ct);
            var item=await dav.StatAsync(c.Account,target,ct);
            if(item.ProviderId!=source.ProviderId)throw new MarbException(503,"files_move_uncertain","Move needs reconciliation.");
            return access.Entry(c,item);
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
