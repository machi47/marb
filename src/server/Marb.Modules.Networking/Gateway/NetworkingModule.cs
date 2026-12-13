using System.Text.Json;
using System.Text.Json.Serialization;
using Marb.Contracts;
using Marb.Core;
using Marb.Modules.Identity;
using Marb.Networking;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Marb.Modules.Networking.Gateway;

// Proposed adapter per issue #3. Implemented by 08, not a second authentication model.
// Revalidate inviter and policy at issuance, bind to household, persist device/session,
// and return the canonical lane 08 session payload. No fake/default provider.
public interface IPairingIdentity
{
    ValueTask<bool> CanInviteAsync(Principal principal, CancellationToken cancellation);
    Task<SessionTokens> EnrollAndIssueAsync(Enrollment enrollment, CancellationToken cancellation);
    Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(Principal principal, Guid userId, CancellationToken cancellation);
    Task RevokeAsync(Principal principal, Guid deviceId, string idempotencyKey, CancellationToken cancellation);
}

public sealed class NetworkingModule : IMarbModule
{
    private static readonly SemaphoreSlim BootstrapRequests = new(64, 64);
    public string Id => "networking";
    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);
        // Host composition must register GatewayIdentity from actual ingress certificate.
        services.TryAddSingleton<ICanonicalServerIdentity, CoreDatabaseServerIdentity>();
        services.TryAddSingleton<GatewayState>();
        services.TryAddSingleton<PairingRateLimiter>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IProviderHealth, NetworkingHealth>());
        services.TryAddScoped<IPairingIdentity, IdentityPairingAuthority>();
        // Host-provisioned, optional same-host official CLI. No user request can
        // choose an executable or its arguments. A protected host IPC adapter
        // registered by the composition owner takes precedence.
        var cli = configuration["Marb:Networking:TailscaleExecutablePath"];
        if (cli is not null)
        {
            if (string.IsNullOrWhiteSpace(cli) || !Path.IsPathFullyQualified(cli) ||
                !string.Equals(Path.GetFullPath(cli), cli, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException("Tailscale diagnostics require a host-managed absolute executable path.");
            services.TryAddSingleton<INetworkPathProbe>(_ => new TailscaleProbe(cli));
        }
    }
    public void MapEndpoints(RouteGroupBuilder routes)
    {
        var pairing = routes.MapGroup("/pairing").AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            RequireHttps(http);
            if (http.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null &&
                !http.RequestServices.GetRequiredService<PairingRateLimiter>().TryAcquire(http.Connection.RemoteIpAddress))
                throw new MarbException(429, "pairing_rate_limited", "Too many pairing attempts.");
            if (!BootstrapRequests.Wait(0)) throw new MarbException(429, "pairing_busy", "Pairing is busy.");
            try { return await next(context); }
            catch (PairingFault fault) { throw new MarbException(fault.Status, fault.Code, "Pairing request could not be completed."); }
            finally { BootstrapRequests.Release(); }
        });
        pairing.MapPost("/offers", async (HttpContext http) =>
        {
            var p = await Inviter(http);
            return Results.Json((await Store(http)).Create(Owner(p), Idempotency(http)));
        });
        pairing.MapGet("/offers/{id:guid}", async (Guid id, HttpContext http) =>
            Results.Json((await Store(http)).Inspect(Owner(await Inviter(http)), id), Json));
        pairing.MapPost("/offers/{id:guid}/decision", async (Guid id, HttpContext http) =>
        {
            var p = await Inviter(http);
            var input = await Body<Decision>(http);
            (await Store(http)).Decide(Owner(p), id, input.Approve, input.ComparisonCode);
            return Results.NoContent();
        });
        pairing.MapPost("/offers/{id:guid}/claim", async (Guid id, HttpContext http) =>
        {
            _ = Authority(http);
            var input = await Body<Claim>(http);
            return Results.Json((await Store(http)).Claim(id, input.ServerId, input.Fingerprint, input.Secret, input.DeviceName));
        }).AllowAnonymous();
        pairing.MapPost("/offers/{id:guid}/status", async (Guid id, HttpContext http) =>
        {
            var input = await Body<Proof>(http);
            return Results.Json(new { state = (await Store(http)).Poll(id, input.ClaimSecret) }, Json);
        }).AllowAnonymous();
        pairing.MapPost("/offers/{id:guid}/redeem", async (Guid id, HttpContext http) =>
        {
            var authority = Authority(http);
            var input = await Body<Proof>(http);
            var enrollment = (await Store(http)).Consume(id, input.ClaimSecret);
            return Results.Json(await authority.EnrollAndIssueAsync(enrollment, http.RequestAborted));
        }).AllowAnonymous();

        routes.MapGet("/devices", async (Guid? userId, HttpContext http) =>
        {
            RequireHttps(http);
            _ = await State(http);
            var principal = await Current(http);
            return Results.Json(await Authority(http).ListDevicesAsync(principal, userId ?? principal.UserId, http.RequestAborted));
        });
        routes.MapDelete("/devices/{id:guid}", async (Guid id, HttpContext http) =>
        {
            RequireHttps(http);
            _ = await State(http);
            await Authority(http).RevokeAsync(await Current(http), id, Idempotency(http), http.RequestAborted);
            return Results.NoContent();
        });
        routes.MapGet("/network", async (HttpContext http) =>
        {
            RequireHttps(http);
            var identity = (await State(http)).Identity;
            return Results.Json(new
            {
                serverId = identity.ServerId,
                origin = identity.Origin.AbsoluteUri,
                fingerprint = identity.Fingerprint
            });
        });
        routes.MapGet("/network/path", async (HttpContext http) =>
        {
            RequireHttps(http);
            _ = await State(http);
            var clock = http.RequestServices.GetRequiredService<TimeProvider>();
            var probe = http.RequestServices.GetService<INetworkPathProbe>();
            if (probe is null) return Results.Json(new NetworkPathSnapshot("unknown", "not_configured", clock.GetUtcNow()));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            try { return Results.Json(await probe.InspectAsync(http.Connection.RemoteIpAddress, deadline.Token).AsTask().WaitAsync(deadline.Token)); }
            catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
            { return Results.Json(new NetworkPathSnapshot("unknown", "unavailable", clock.GetUtcNow())); }
        });
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };
    private sealed class Claim
    {
        public Guid ServerId { get; init; }
        public string? Fingerprint { get; init; }
        public string? Secret { get; init; }
        public string? DeviceName { get; init; }
    }
    private sealed class Proof { public string? ClaimSecret { get; init; } }
    private sealed class Decision { public required bool Approve { get; init; } public string? ComparisonCode { get; init; } }
    private static async Task<T> Body<T>(HttpContext http) where T : class
    {
        const int limit = 4096;
        if (!http.Request.HasJsonContentType()) throw new MarbException(415, "json_required", "JSON required.");
        if (http.Request.ContentLength > limit) throw TooLarge();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var data = new byte[limit + 1];
        var count = 0;
        try
        {
            while (count < data.Length)
            {
                var read = await http.Request.Body.ReadAsync(data.AsMemory(count), deadline.Token);
                if (read == 0) break;
                count += read;
            }
            if (count > limit) throw TooLarge();
            return JsonSerializer.Deserialize<T>(data.AsSpan(0, count), Json)
                ?? throw new JsonException();
        }
        catch (JsonException) { throw new MarbException(400, "invalid_json", "Invalid pairing request."); }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        { throw new MarbException(408, "body_timeout", "Request body timed out."); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(data); }
    }
    private static MarbException TooLarge() => new(413, "pairing_body_too_large", "Request is too large.");
    private static void RequireHttps(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        if (http.Request.Headers.TryGetValue("Sec-Fetch-Site", out var site) && site.Any(v => v == "cross-site"))
            throw new MarbException(403, "forbidden", "Cross-site requests are not permitted.");
        if (!http.Request.IsHttps) throw new MarbException(400, "https_required", "HTTPS is required.");
    }
    private static string Idempotency(HttpContext http)
    {
        var v = http.Request.Headers["Idempotency-Key"];
        if (v.Count != 1 || string.IsNullOrWhiteSpace(v[0]) || v[0]!.Length > 128 || v[0]!.Any(c => c < 33 || c > 126))
            throw new MarbException(400, "invalid_idempotency_key", "A valid Idempotency-Key is required.");
        return v[0]!;
    }
    private static MarbException Unavailable() => new(503, "pairing_unavailable", "Pairing is not configured.");
    private static IPairingIdentity Authority(HttpContext http) =>
        http.RequestServices.GetService<IdentityService>() is null ? throw Unavailable() :
            http.RequestServices.GetService<IPairingIdentity>() ?? throw Unavailable();
    private static async ValueTask<GatewayStateSnapshot> State(HttpContext http) =>
        await http.RequestServices.GetRequiredService<GatewayState>().ResolveAsync(http.RequestAborted) ?? throw Unavailable();
    private static async ValueTask<PairingStore> Store(HttpContext http) => (await State(http)).Store;
    private static async ValueTask<Principal> Current(HttpContext http)
    {
        var p = await http.RequestServices.GetRequiredService<ICurrentPrincipal>().GetAsync(http.RequestAborted);
        return p is { IsValid: true } ? p : throw new MarbException(401, "unauthenticated", "A valid Marb session is required.");
    }
    private static async ValueTask<Principal> Inviter(HttpContext http)
    {
        var p = await Current(http);
        if (!await Authority(http).CanInviteAsync(p, http.RequestAborted))
            throw new MarbException(403, "forbidden", "Pairing is not permitted.");
        return p;
    }
    private static PairOwner Owner(Principal p) => new(p.HouseholdId, p.UserId, p.DeviceId, p.SessionId);
}
