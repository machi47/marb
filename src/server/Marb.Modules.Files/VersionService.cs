using System.Security.Cryptography;
using System.Net.Http.Headers;
using System.Text.Json;
using Marb.Contracts;
using Microsoft.AspNetCore.DataProtection;

namespace Marb.Modules.Files;

public sealed record FileVersion(string locator,DateTimeOffset? modifiedAt,long sizeBytes);
public sealed record RecoverVersion(string locator,string? folder,string name);
internal sealed record VersionReference(OwnerScope Scope,string Binding,string ProviderId,string Revision,string ETag,long Size);

/// <summary>Native Nextcloud version history. Recovery copies old bytes into a
/// new verified file; never destroys the current version or assumes a quota delta.</summary>
public sealed class VersionService(FilesAccess access,NextcloudDav dav,UploadService uploads,FilesConfiguration config,IDataProtectionProvider protection)
{
    private static readonly SemaphoreSlim Slots=new(2);
    private readonly IDataProtector protector=protection.CreateProtector("Marb.Files.Version.v1");

    private static bool ValidRevision(DavItem item)=>
        !item.Directory&&long.TryParse(item.Path,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var n)&&
        n>=0&&n.ToString(System.Globalization.CultureInfo.InvariantCulture)==item.Path&&item.Size is >=0&&item.ETag==item.Path;
    private async Task<DavItem> VersionAsync(DriveContext c,DavItem file,VersionReference reference,CancellationToken ct)
    {
        var entries=await dav.ListVersionsAsync(c.Account,file.ProviderId,ct);
        var match=entries.Where(x=>x.Path==reference.Revision&&ValidRevision(x)).ToArray();
        if(match.Length!=1||match[0].Size!=reference.Size||match[0].ETag!=reference.ETag)
            throw new MarbException(409,"files_version_changed","Historical version is missing or changed.");
        return match[0];
    }
    public async Task<IReadOnlyList<FileVersion>> ListAsync(string locator,CancellationToken ct)
    {
        var c=await access.GetAsync("files.read",ct);
        var item=await access.ResolveAsync(c,locator,"files.read",false,ct);
        if(item.Directory)throw new MarbException(409,"files_not_file","Expected a file.");
        var entries=await dav.ListVersionsAsync(c.Account,item.ProviderId,ct);
        if(entries.Count>101)throw new MarbException(413,"files_version_listing_limit","Historical version listing exceeds the supported limit.");
        var result=new List<FileVersion>();
        foreach(var version in entries.Where(v=>v.Path.Length!=0))
        {
            if(!ValidRevision(version))throw new MarbException(503,"files_invalid_provider_response","Invalid historical version.");
            var reference=new VersionReference(c.Scope,c.Binding,item.ProviderId,version.Path,version.Path,version.Size!.Value);
            result.Add(new FileVersion(protector.Protect(JsonSerializer.Serialize(reference)),version.Modified,version.Size.Value));
        }
        return result.OrderByDescending(v=>v.modifiedAt).ToArray();
    }
    private VersionReference Decode(string token)
    {
        try
        {
            if(string.IsNullOrEmpty(token)||token.Length>16384)throw new CryptographicException();
            return JsonSerializer.Deserialize<VersionReference>(protector.Unprotect(token))??throw new JsonException();
        }
        catch(Exception e)when(e is CryptographicException or JsonException or FormatException)
        {throw new MarbException(404,"files_version_not_found","Historical version not found.");}
    }
    public static void ValidateVersionDownload(HttpResponseMessage response,RangeHeaderValue? range,string revision,long size)
    {
        static MarbException Invalid()=>new(503,"files_invalid_provider_response","Historical download metadata is inconsistent.");
        if(!long.TryParse(revision,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var rev)||
           rev<0||rev.ToString(System.Globalization.CultureInfo.InvariantCulture)!=revision||
           !response.Headers.TryGetValues("ETag",out var tags)||!tags.SequenceEqual(new[]{revision},StringComparer.Ordinal)||
           response.Content.Headers.ContentEncoding.Count!=0||size<0)throw Invalid();
        if(range is null)
        {
            if(response.StatusCode!=System.Net.HttpStatusCode.OK||
                response.Content.Headers.ContentLength is long length&&length!=size)throw Invalid();
            return;
        }
        // Recovery only requests an open-ended range from a durable offset.
        var part=range.Ranges.Single();
        if(part.From is not long from||from<0||from>=size||part.To is not null||
           response.StatusCode!=System.Net.HttpStatusCode.PartialContent||
           response.Content.Headers.ContentRange is not {Unit:"bytes"} contentRange||
           contentRange.From!=from||contentRange.To!=size-1||contentRange.Length!=size||
           response.Content.Headers.ContentLength is long count&&count!=size-from)throw Invalid();
    }
    private static async Task<string> HashAsync(Stream stream,long size,CancellationToken ct)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bytes=new byte[128*1024];long total=0;
        while(true)
        {
            var n=await stream.ReadAsync(bytes,ct);if(n==0)break;
            total=checked(total+n);if(total>size)throw new MarbException(409,"files_length_mismatch","Historical version length changed.");
            hash.AppendData(bytes,0,n);
        }
        if(total!=size)throw new MarbException(409,"files_length_mismatch","Historical version length changed.");
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
    public async Task<UploadStatus> RecoverAsync(RecoverVersion request,string key,CancellationToken ct)
    {
        if(!await Slots.WaitAsync(TimeSpan.FromSeconds(2),ct))throw new MarbException(429,"files_transfer_busy","File transfer capacity is busy.");
        try
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromHours(1));ct=deadline.Token;
            var c=await access.GetAsync("files.restore",ct);
            var reference=Decode(request.locator);
            if(reference.Scope!=c.Scope||reference.Binding!=c.Binding)
                throw new MarbException(404,"files_version_not_found","Historical version not found.");
            if(reference.Size<0||reference.Size>config.MaximumBytes)
                throw new MarbException(413,"files_too_large","Historical version exceeds upload limit.");
            var file=await dav.FindByIdAsync(c.Account,reference.ProviderId,ct);
            await access.RequireAsync(c,"files.restore",file,ct);
            await access.RequireAsync(c,"files.read",file,ct);
            await VersionAsync(c,file,reference,ct);
            if(reference.ETag!=reference.Revision)throw new MarbException(409,"files_version_changed","Historical revision changed.");
            string digest;
            using(var response=await dav.ReadVersionAsync(c.Account,reference.ProviderId,reference.Revision,null,ct))
            {
                ValidateVersionDownload(response,null,reference.Revision,reference.Size);
                await using var input=await response.Content.ReadAsStreamAsync(ct);
                digest=await HashAsync(input,reference.Size,ct);
            }
            var restoreKey="version-"+FileJournal.Key(c.Scope,key);
            await access.RevalidateAsync(c,"files.restore",ct);
            var status=await uploads.BeginAsync(new BeginUpload(request.folder,request.name,reference.Size,digest),restoreKey,ct);
            if(status.state=="complete")return status;
            if(status.state=="receiving"&&status.receivedBytes<reference.Size)
            {
                var offset=status.receivedBytes;
                var range=offset==0?null:new RangeHeaderValue(offset,null);
                using var response=await dav.ReadVersionAsync(c.Account,reference.ProviderId,reference.Revision,range,ct);
                ValidateVersionDownload(response,range,reference.Revision,reference.Size);
                await using var input=await response.Content.ReadAsStreamAsync(ct);
                var bytes=new byte[FilesConfiguration.ChunkBytes];
                try
                {
                    while(offset<reference.Size)
                    {
                        var count=(int)Math.Min(bytes.Length,reference.Size-offset);
                        if(await input.ReadAtLeastAsync(bytes.AsMemory(0,count),count,false,ct)!=count)
                            throw new MarbException(409,"files_length_mismatch","Historical version changed.");
                        await access.RevalidateAsync(c,"files.restore",ct);
                        using var chunk=new MemoryStream(bytes,0,count,false);
                        status=await uploads.AppendAsync(status.id,offset,count,chunk,ct);
                        offset+=count;
                        if(status.receivedBytes!=offset)
                            throw new MarbException(409,"files_offset_conflict","Concurrent recovery changed upload state.");
                    }
                    if(await input.ReadAsync(bytes.AsMemory(0,1),ct)!=0)
                        throw new MarbException(409,"files_length_mismatch","Historical version changed.");
                }
                finally{CryptographicOperations.ZeroMemory(bytes);}
            }
            await access.RevalidateAsync(c,"files.restore",ct);
            return await uploads.FinishAsync(status.id,ct);
        }
        finally{Slots.Release();}
    }
}
