using System.Net.Http.Headers;
using Marb.Contracts;
#if MARB_PHOTO_COMPRESSION_SOURCE
using Marb.Modules.Compression;
#endif
using Marb.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
namespace Marb.Modules.Photos;

public sealed class PhotosModule : IMarbModule
{
    public string Id => "photos";
    public void RegisterServices(IServiceCollection services,IConfiguration configuration)
    {
        var options = configuration.GetSection("Photos").Get<PhotoOptions>() ?? new();
        services.AddSingleton(options);
        services.AddSingleton(PostgresPhotoMetadata.Migration());
        services.AddSingleton(PostgresPhotoMetadata.CleanupMigration());
        services.TryAddSingleton(TimeProvider.System);
        services.AddHostedService<PhotoCleanupWorker>();
        services.AddScoped<IPhotoExpiredQuotaRecovery,ExpiredQuotaRecovery>();
        services.AddSingleton<IPhotoMetadata,PostgresPhotoMetadata>();
        services.AddSingleton<PhotoJournal>();
        services.AddScoped<ProtectedPhotoAccountResolver>();
        services.AddScoped<IPhotoAccountResolver>(sp=>sp.GetRequiredService<ProtectedPhotoAccountResolver>());
        services.AddScoped<IPhotoActorAccountResolver>(sp=>sp.GetRequiredService<ProtectedPhotoAccountResolver>());
#if MARB_PHOTO_COMPRESSION_SOURCE
        services.AddScoped<ICompressionProviderSource,PhotoCompressionSource>();
#endif
        services.AddHttpClient<ImmichClient>(client => client.Timeout = TimeSpan.FromMinutes(10))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
            .RemoveAllLoggers();
        services.AddScoped<PhotoService>();
        services.AddTransient<IProviderHealth,PhotoHealth>();
    }
    private static async Task<OwnerScope> ScopeAsync(HttpContext http,string operation,Guid? id = null,Guid? ownerUserId = null)
    {
        var p = await http.RequestServices.GetRequiredService<ICurrentPrincipal>().GetAsync(http.RequestAborted);
        if (p is null || !p.IsValid) throw new MarbException(401,"unauthenticated","A valid Marb session is required.");
        var scope = new OwnerScope(p.HouseholdId,ScopeKind.PrivateUser,ownerUserId ?? p.UserId);
        await ModuleComposition.RequireScopeAsync(http,scope,operation,id);
        return scope;
    }
    public void MapEndpoints(RouteGroupBuilder routes)
    {
        var photos = routes.MapGroup("/photos");
        photos.MapPost("/uploads",async (HttpContext h,PhotoStart input,PhotoService svc) =>
        {
            var scope = await ScopeAsync(h,"photos.upload");
            if (!Guid.TryParse(h.Request.Headers["Idempotency-Key"].ToString(),out var key))
                throw PhotoErrors.Invalid("Idempotency-Key must be a UUID.");
            return await svc.StartAsync(scope,key,input,h.RequestAborted);
        });
        photos.MapGet("/uploads/{id:guid}",async (HttpContext h,Guid id,PhotoService svc) =>
            await svc.StatusAsync(await ScopeAsync(h,"photos.upload"),id,h.RequestAborted));
        photos.MapPatch("/uploads/{id:guid}",async (HttpContext h,Guid id,PhotoService svc) =>
        {
            var scope = await ScopeAsync(h,"photos.upload");
            if (!long.TryParse(h.Request.Headers["Upload-Offset"].ToString(),out var offset) ||
                h.Request.ContentLength is not long length ||
                !string.Equals(h.Request.ContentType,"application/octet-stream",StringComparison.OrdinalIgnoreCase))
                throw PhotoErrors.Invalid("A raw chunk, Content-Length and Upload-Offset are required.");
            return await svc.AppendAsync(scope,id,offset,length,h.Request.Body,h.RequestAborted);
        }).WithMetadata(new MarbRequestBodyLimit(16L*1024*1024));
        photos.MapPost("/uploads/{id:guid}/complete",async (HttpContext h,Guid id,PhotoService svc) =>
            await svc.FinishAsync(await ScopeAsync(h,"photos.upload"),id,h.RequestAborted));
        photos.MapDelete("/uploads/{id:guid}",async (HttpContext h,Guid id,PhotoService svc) =>
            await svc.AbortAsync(await ScopeAsync(h,"photos.upload"),id,h.RequestAborted));
        photos.MapGet("/assets",async (HttpContext h,PhotoService svc,string? cursor,int? limit,string? query,bool? favorite,Guid? albumId) =>
            await svc.ListAsync(await ScopeAsync(h,"photos.read"),cursor,limit ?? 50,query,favorite,albumId,h.RequestAborted));
        photos.MapPut("/assets/{id:guid}/favorite",async (HttpContext h,Guid id,FavoriteInput input,PhotoService svc) =>
            await svc.FavoriteAsync(await ScopeAsync(h,"photos.favorite",id),id,input.Favorite,h.RequestAborted));
        photos.MapPut("/assets/{id:guid}/motion",async (HttpContext h,Guid id,MotionInput input,PhotoService svc) =>
        {
            var scope = await ScopeAsync(h,"photos.update",id);
            await ModuleComposition.RequireScopeAsync(h,scope,"photos.update",input.VideoAssetId);
            return await svc.LinkMotionAsync(scope,id,input.VideoAssetId,h.RequestAborted);
        });
        photos.MapGet("/albums",async (HttpContext h,PhotoService svc) =>
            await svc.AlbumsAsync(await ScopeAsync(h,"photos.read"),h.RequestAborted));
        photos.MapPut("/albums/{id:guid}",async (HttpContext h,Guid id,AlbumInput input,PhotoService svc) =>
            await svc.PutAlbumAsync(await ScopeAsync(h,"photos.albums.write"),id,input,h.RequestAborted));
        photos.MapGet("/assets/{id:guid}",async (HttpContext h,Guid id,Guid? ownerUserId,PhotoService svc) =>
            await svc.GetAsync(await ScopeAsync(h,"photos.read",id,ownerUserId),id,h.RequestAborted));
        photos.MapGet("/assets/{id:guid}/{variant}",async (HttpContext h,Guid id,string variant,Guid? ownerUserId,PhotoService svc) =>
        {
            if (variant is not ("original" or "thumbnail" or "playback")) throw PhotoErrors.Missing();
            var scope = await ScopeAsync(h,variant=="original" ? "photos.download" : "photos.read",id,ownerUserId);
            RangeHeaderValue? range = null;
            if (h.Request.Headers.TryGetValue("Range",out var raw))
            {
                if (!RangeHeaderValue.TryParse(raw.ToString(),out range) || range.Unit!="bytes" || range.Ranges.Count!=1)
                    throw PhotoErrors.Invalid("Only a single byte range is supported.");
            }
            string? ifMatch=null;
            if(h.Request.Headers.TryGetValue("If-Match",out var conditions))
            {
                if(conditions.Count!=1||conditions[0] is not string value||value.Length>100)
                    throw PhotoErrors.Invalid("A single original version tag is required.");
                ifMatch=value;
            }
            using var response = await svc.ReadAsync(scope,id,variant,range,h.RequestAborted,ifMatch);
            if (response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                h.Response.StatusCode = 416;
                if (response.Content.Headers.ContentRange is not null)
                    h.Response.Headers["Content-Range"] = response.Content.Headers.ContentRange.ToString();
                return;
            }
            var type = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            if (type.Equals("image/svg+xml",StringComparison.OrdinalIgnoreCase) ||
                !(type.StartsWith("image/",StringComparison.OrdinalIgnoreCase) ||
                  type.StartsWith("video/",StringComparison.OrdinalIgnoreCase) || type=="application/octet-stream"))
                throw PhotoErrors.Unavailable("Unexpected provider media type.");
            h.Response.StatusCode = (int)response.StatusCode;
            h.Response.ContentType = type;
            h.Response.Headers["Cache-Control"]="private, no-store";
            h.Response.Headers["X-Content-Type-Options"]="nosniff";
            if (variant=="original") h.Response.Headers["Content-Disposition"]="attachment";
            if (response.Content.Headers.ContentRange is not null)
                h.Response.Headers["Content-Range"]=response.Content.Headers.ContentRange.ToString();
            var limit=variant=="thumbnail"?2L*1024*1024:
                variant=="original"?response.Content.Headers.ContentLength!.Value:
                h.RequestServices.GetRequiredService<PhotoOptions>().MaxAssetBytes;
            if(limit<=0||response.Content.Headers.ContentLength is long declared&&declared>limit)
                throw PhotoErrors.Unavailable("Provider media exceeds the response limit.");
            if (response.Content.Headers.ContentLength is long length) h.Response.ContentLength=length;
            if (response.Headers.AcceptRanges.Contains("bytes")) h.Response.Headers["Accept-Ranges"]="bytes";
            if(variant=="original"&&response.Headers.ETag is not null)
                h.Response.Headers["ETag"]=response.Headers.ETag.ToString();
            await PhotoMediaRules.CopyAsync(response.Content,h.Response.Body,limit,h.RequestAborted);
        });
    }
}
internal sealed class PhotoHealth(ImmichClient immich,PhotoOptions options,IServiceProvider services) : IProviderHealth
{
    public string CapabilityId => "photos";
    public async ValueTask<Capability> CheckAsync(CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(options.StagingRoot)||!Path.IsPathFullyQualified(options.StagingRoot)||
           options.MaxAssetBytes<=0||options.MaxChunkBytes is <=0 or >16*1024*1024)
            return new(CapabilityId,CapabilityState.Unavailable,"photo_stage_configuration_invalid",ImmichClient.Version);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await services.GetRequiredService<PhotoJournal>().EnsureBoundAsync(deadline.Token);
            await immich.CheckVersionAsync(deadline.Token);
            return new(CapabilityId,CapabilityState.Degraded,
                "photo_qualification_pending",ImmichClient.Version);
        }
        catch (OperationCanceledException) when(!ct.IsCancellationRequested)
        { return new(CapabilityId,CapabilityState.Unavailable,"immich_health_timeout",ImmichClient.Version); }
        catch (MarbException) { return new(CapabilityId,CapabilityState.Unavailable,"photo_stage_or_provider_unavailable",ImmichClient.Version); }
        catch (Exception e) when(e is Npgsql.NpgsqlException or IOException or UnauthorizedAccessException or InvalidOperationException)
        { return new(CapabilityId,CapabilityState.Unavailable,"photo_stage_or_database_unavailable",ImmichClient.Version); }
    }
}
