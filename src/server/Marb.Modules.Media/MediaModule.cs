using System.Net;
using Marb.Contracts;
using Marb.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Marb.Modules.Media;

public sealed class MediaModule : IMarbModule
{
    public string Id => "media";
    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MediaOptions>(configuration.GetSection("Marb:Media"));
        services.AddDataProtection();
        services.AddHttpClient(JellyfinClient.ClientName, c => c.Timeout = TimeSpan.FromSeconds(45))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(5), MaxConnectionsPerServer = 32,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            }).RemoveAllLoggers();
        services.AddSingleton<JellyfinClient>();
        services.AddScoped<IMediaCredentialResolver, MediaCredentialResolver>();
        services.AddScoped<MediaGateway>();
        services.AddScoped<IProviderHealth, MediaHealth>();
    }
    public void MapEndpoints(RouteGroupBuilder routes)
    {
        var g = routes.MapGroup("/media");
        g.MapGet("/libraries", (MediaGateway m, CancellationToken ct) => m.LibrariesAsync(ct));
        g.MapGet("/libraries/{library}/items", (string library, string? cursor, int? limit,
            MediaGateway m, CancellationToken ct) => m.ItemsAsync(library, cursor, limit ?? 50, ct));
        g.MapGet("/items/{item}", (string item, MediaGateway m, CancellationToken ct) => m.DetailsAsync(item, ct));
        g.MapPost("/items/{item}/playback", (string item, PlaybackRequest request, MediaGateway m, CancellationToken ct) =>
            m.PlaybackAsync(item, request, ct));
        g.MapPut("/items/{item}/progress", async (string item, ProgressRequest request, MediaGateway m, CancellationToken ct) =>
            Results.Ok(new { positionTicks = await m.ProgressAsync(item, request, ct) }));
        g.MapMethods("/items/{item}/download", ["GET", "HEAD"], (HttpContext http, string item, MediaGateway m) =>
            m.DownloadAsync(http, item));
        g.MapMethods("/streams/{token}", ["GET", "HEAD"], (HttpContext http, string token, MediaGateway m) =>
            m.StreamAsync(http, token));
    }
}

internal sealed class MediaHealth(JellyfinClient client, IOptionsMonitor<MediaOptions> options,
    IMediaCredentialResolver credentials) : IProviderHealth
{
    public string CapabilityId => "media";
    public async ValueTask<Capability> CheckAsync(CancellationToken ct)
    {
        if (!options.CurrentValue.Enabled || options.CurrentValue.Origin is null)
            return new(CapabilityId, CapabilityState.Unavailable, "media_unconfigured", JellyfinClient.Version);
        if (!credentials.IsConfigured)
            return new(CapabilityId, CapabilityState.Unavailable, "media_identity_unavailable", JellyfinClient.Version);
        try
        {
            await client.VerifyVersionAsync(ct);
            return new(CapabilityId, CapabilityState.Degraded, "provider_reachable_pending_user_and_playback_qualification", JellyfinClient.Version);
        }
        catch (MarbException ex) { return new(CapabilityId, CapabilityState.Unavailable, ex.Code, JellyfinClient.Version); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return new(CapabilityId, CapabilityState.Unavailable, "media_provider_timeout", JellyfinClient.Version); }
    }
}
