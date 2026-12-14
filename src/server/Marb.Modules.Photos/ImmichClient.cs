using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Marb.Contracts;
using Microsoft.Extensions.Logging;
namespace Marb.Modules.Photos;

// Independently implemented HTTP adapter for Immich v3.4.2 (see upstream/patches/immich).
internal sealed class ImmichClient(HttpClient http, PhotoOptions options, IPhotoAccountResolver accounts, ILogger<ImmichClient> logger)
{
    public const string Version = "3.4.2";
    private Uri Origin()
    {
        if (!Uri.TryCreate(options.ImmichOrigin,UriKind.Absolute,out var uri) ||
            (uri.Scheme != "https" && uri.Scheme != "http") || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath != "/")
            throw PhotoErrors.Unavailable("Immich internal origin is not configured.");
        return uri;
    }
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string relative, PhotoMapping? mapping,
        HttpContent? content, CancellationToken ct, RangeHeaderValue? range = null)
    {
        using var req = new HttpRequestMessage(method,new Uri(Origin(),relative));
        if (mapping is not null) req.Headers.Add("x-api-key",mapping.ApiKey!);
        req.Headers.Range = range;
        req.Content = content;
        try
        {
            var response = await http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,ct);
            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                return response;
            logger.LogWarning("Immich request failed with HTTP {Status}",(int)response.StatusCode);
            response.Dispose();
            throw PhotoErrors.Unavailable("Immich rejected the operation or is not ready.");
        }
        catch (HttpRequestException) { throw PhotoErrors.Unavailable("Cannot reach Immich."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw PhotoErrors.Unavailable("Immich request timed out."); }
    }
    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode) throw PhotoErrors.Unavailable();
        // Provider metadata responses used here are small; cap before deserializing.
        if (response.Content.Headers.ContentLength is > 1048576) throw PhotoErrors.Unavailable("Unexpected provider response.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var bytes = new byte[8192];
        int n;
        while ((n = await stream.ReadAsync(bytes,ct)) != 0)
        {
            if (buffer.Length + n > 1048576) throw PhotoErrors.Unavailable("Unexpected provider response.");
            await buffer.WriteAsync(bytes.AsMemory(0,n),ct);
        }
        try
        {
            using var doc = JsonDocument.Parse(buffer.ToArray());
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw PhotoErrors.Unavailable("Unexpected provider response.");
            return doc.RootElement.Clone();
        }
        catch (JsonException) { throw PhotoErrors.Unavailable("Unexpected provider response."); }
    }
    public async Task CheckVersionAsync(CancellationToken ct)
    {
        using var r = await SendAsync(HttpMethod.Get,"api/server/version",null,null,ct);
        var j = await JsonAsync(r,ct);
        if (!j.TryGetProperty("major",out var a) || !j.TryGetProperty("minor",out var b) ||
            !j.TryGetProperty("patch",out var c) || a.ValueKind != JsonValueKind.Number ||
            b.ValueKind != JsonValueKind.Number || c.ValueKind != JsonValueKind.Number ||
            !a.TryGetInt32(out var major) || !b.TryGetInt32(out var minor) || !c.TryGetInt32(out var patch) ||
            major!=3 || minor!=4 || patch!=2)
            throw PhotoErrors.Unavailable("Immich version is not the pinned compatible release.");
    }
    public async Task<PhotoMapping> OpenAsync(OwnerScope scope, Guid? expected, string operation,
        Guid? assetId,CancellationToken ct)
    {
        var mapping = await accounts.ResolveAsync(scope,operation,assetId,ct);
        return await ConfirmAccountAsync(mapping,expected,ct);
    }
    internal async Task<PhotoMapping> ConfirmAccountAsync(PhotoMapping mapping,Guid? expected,CancellationToken ct)
    {
        if (expected.HasValue && expected != mapping.ProviderUserId)
            throw PhotoErrors.Unavailable("Photo account mapping changed; reconciliation required.");
        await CheckVersionAsync(ct);
        using var r = await SendAsync(HttpMethod.Get,"api/users/me",mapping,null,ct);
        var j = await JsonAsync(r,ct);
        if (!j.TryGetProperty("id",out var id) || id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var user) || user != mapping.ProviderUserId ||
            !j.TryGetProperty("isAdmin",out var admin) || admin.ValueKind != JsonValueKind.False)
            throw PhotoErrors.Unavailable("Immich account is not the expected non-admin user.");
        return mapping;
    }
    // Immich's SHA1 bulk check is only an owner-scoped lookup, not an integrity proof.
    // The caller must independently SHA256-verify the returned original before accounting.
    public async Task<Guid?> FindCommittedAsync(PhotoMapping mapping,Transfer transfer,string path,CancellationToken ct)
    {
        await using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
        var sha1=Convert.ToHexStringLower(await SHA1.HashDataAsync(file,ct));
        var requestId=transfer.Id.ToString("D");
        using var response=await SendAsync(HttpMethod.Post,"api/assets/bulk-upload-check",mapping,
            JsonContent.Create(new{assets=new[]{new{id=requestId,checksum=sha1}}}),ct);
        var json=await JsonAsync(response,ct);
        if(!json.TryGetProperty("results",out var results)||results.ValueKind!=JsonValueKind.Array||results.GetArrayLength()!=1)
            throw PhotoErrors.Unavailable("Unexpected provider lookup response.");
        var result=results[0];
        if(result.ValueKind!=JsonValueKind.Object||!result.TryGetProperty("id",out var id)||
           id.ValueKind!=JsonValueKind.String||id.GetString()!=requestId||
           !result.TryGetProperty("action",out var action)||action.ValueKind!=JsonValueKind.String)
            throw PhotoErrors.Unavailable("Unexpected provider lookup response.");
        if(action.GetString()=="accept")return null;
        if(action.GetString()!="reject"||!result.TryGetProperty("reason",out var reason)||
           reason.ValueKind!=JsonValueKind.String||reason.GetString()!="duplicate"||
           !result.TryGetProperty("isTrashed",out var trashed)||trashed.ValueKind!=JsonValueKind.False||
           !result.TryGetProperty("assetId",out var asset)||asset.ValueKind!=JsonValueKind.String||
           !asset.TryGetGuid(out var providerId)||providerId==Guid.Empty)
            throw PhotoErrors.Conflict("Provider duplicate cannot be safely recovered.");
        return providerId;
    }
    public async Task<Guid> UploadAsync(PhotoMapping mapping, Transfer transfer, string path, CancellationToken ct)
    {
        await using var file = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
        using var form = new MultipartFormDataContent();
        var payload = new StreamContent(file);
        payload.Headers.ContentType = MediaTypeHeaderValue.Parse(transfer.Input.MimeType);
        form.Add(payload,"assetData",transfer.Input.Name);
        form.Add(new StringContent(transfer.Input.CapturedAt.UtcDateTime.ToString("O")),"fileCreatedAt");
        form.Add(new StringContent(transfer.Input.ModifiedAt.UtcDateTime.ToString("O")),"fileModifiedAt");
        using var r = await SendAsync(HttpMethod.Post,"api/assets",mapping,form,ct);
        var j = await JsonAsync(r,ct);
        if (!j.TryGetProperty("id",out var id) || id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var result) || result == Guid.Empty ||
            !j.TryGetProperty("status",out var s) || s.ValueKind != JsonValueKind.String || s.GetString() is not ("created" or "duplicate"))
            throw PhotoErrors.Unavailable("Unexpected Immich upload response.");
        return result;
    }
    private async Task<JsonElement> OwnedMetadataAsync(PhotoMapping mapping, Guid id, CancellationToken ct)
    {
        using var r = await SendAsync(HttpMethod.Get,$"api/assets/{id:D}",mapping,null,ct);
        var j = await JsonAsync(r,ct);
        if (!j.TryGetProperty("ownerId",out var owner) || owner.ValueKind != JsonValueKind.String || !owner.TryGetGuid(out var ownerId) ||
            ownerId != mapping.ProviderUserId || !j.TryGetProperty("isTrashed",out var trashed) ||
            trashed.ValueKind != JsonValueKind.False || !j.TryGetProperty("isOffline",out var offline) ||
            offline.ValueKind != JsonValueKind.False)
            throw PhotoErrors.Unavailable("Provider asset is not an available owned original.");
        return j;
    }
    public async Task AssertOwnedAsync(PhotoMapping mapping, Guid id, CancellationToken ct) =>
        _ = await OwnedMetadataAsync(mapping,id,ct);
    private static Guid? MotionLink(JsonElement j)
    {
        if (!j.TryGetProperty("livePhotoVideoId",out var link))
            throw PhotoErrors.Unavailable("Provider motion association is not observable.");
        if (link.ValueKind == JsonValueKind.Null) return null;
        if (link.ValueKind != JsonValueKind.String || !link.TryGetGuid(out var id) || id == Guid.Empty)
            throw PhotoErrors.Unavailable("Invalid provider motion association.");
        return id;
    }
    public async Task LinkMotionAsync(PhotoMapping mapping, Guid still, Guid video,CancellationToken ct)
    {
        await AssertOwnedAsync(mapping,video,ct);
        var current = MotionLink(await OwnedMetadataAsync(mapping,still,ct));
        if (current.HasValue && current != video)
            throw PhotoErrors.Conflict("The still already has a different motion component; no replacement is permitted.");
        if (!current.HasValue)
        {
            using var r = await SendAsync(HttpMethod.Patch,$"api/assets/{still:D}",mapping,
                JsonContent.Create(new { livePhotoVideoId = video }),ct);
            if (MotionLink(await JsonAsync(r,ct)) != video)
                throw PhotoErrors.Unavailable("Provider did not confirm the motion association.");
        }
        if (MotionLink(await OwnedMetadataAsync(mapping,still,ct)) != video)
            throw PhotoErrors.Unavailable("Provider motion association could not be verified.");
        await AssertOwnedAsync(mapping,video,ct);
    }
    public async Task VerifyAsync(PhotoMapping mapping, Guid providerId, PhotoStart expected, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(30));
        ct = deadline.Token;
        await AssertOwnedAsync(mapping,providerId,ct);
        using var r = await SendAsync(HttpMethod.Get,$"api/assets/{providerId:D}/original",mapping,null,ct);
        if (r.StatusCode != HttpStatusCode.OK ||
            (r.Content.Headers.ContentLength is long size && size != expected.Size))
            throw PhotoErrors.Conflict("Stored original length differs.");
        await using var stream = await r.Content.ReadAsStreamAsync(ct);
        var hash = await HashAsync(stream,expected.Size,ct);
        if (!StringComparer.Ordinal.Equals(hash,expected.Sha256))
            throw PhotoErrors.Conflict("Stored original checksum differs.");
    }
    internal static async Task<string> HashAsync(Stream stream,long length,CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long total = 0;
        int n;
        while ((n = await stream.ReadAsync(buffer,ct)) != 0)
        {
            total += n;
            if (total > length) throw PhotoErrors.Conflict("Original exceeds declared length.");
            hash.AppendData(buffer,0,n);
        }
        if (total != length) throw PhotoErrors.Conflict("Original is incomplete.");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    public async Task SetFavoriteAsync(PhotoMapping mapping,Guid id,bool favorite,CancellationToken ct)
    {
        await AssertOwnedAsync(mapping,id,ct);
        using var r = await SendAsync(HttpMethod.Patch,$"api/assets/{id:D}",mapping,
            JsonContent.Create(new { isFavorite = favorite }),ct);
        var j = await JsonAsync(r,ct);
        if (!j.TryGetProperty("isFavorite",out var state) ||
            state.ValueKind != (favorite ? JsonValueKind.True : JsonValueKind.False))
            throw PhotoErrors.Unavailable("Provider did not confirm favorite state.");
    }
    public async Task<HttpResponseMessage> ReadAsync(PhotoMapping mapping,Guid id,string variant,
        RangeHeaderValue? range,CancellationToken ct)
    {
        await AssertOwnedAsync(mapping,id,ct);
        var suffix = variant switch {
            "original" => "original", "thumbnail" => "thumbnail?size=thumbnail",
            "playback" => "video/playback", _ => throw PhotoErrors.Invalid("Invalid media variant.") };
        return await SendAsync(HttpMethod.Get,$"api/assets/{id:D}/{suffix}",mapping,null,ct,range);
    }
}
