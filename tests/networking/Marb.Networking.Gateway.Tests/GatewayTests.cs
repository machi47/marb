using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Marb.Core;
using Marb.Modules.Identity;
using Marb.Modules.Networking;
using Marb.Modules.Networking.Gateway;
using Marb.Networking;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Marb.Networking.Gateway.Tests;

public sealed class GatewayTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static bool Linux => OperatingSystem.IsLinux();
    public static bool DisposableDatabase => Linux &&
        Environment.GetEnvironmentVariable("MARB_NETWORKING_TEST_DISPOSABLE") == "1";

    private sealed class Canonical(Guid id) : ICanonicalServerIdentity
    {
        public Guid? Current = id;
        public ValueTask<Guid?> ReadAsync(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Current);
        }
    }

    [Fact]
    public async Task CanonicalIdentityCannotSwitchInRunningGateway()
    {
        var clock = new ManualClock();
        var id = Guid.NewGuid();
        using var cert = Ingress.CreateLocalCertificate("https://127.0.0.1:8443", clock);
        var canonical = new Canonical(id);
        using var services = new ServiceCollection()
            .AddSingleton(new GatewayTlsBinding(new Uri("https://127.0.0.1:8443"), cert, null))
            .BuildServiceProvider();
        var state = new GatewayState(services, canonical, clock);
        var ct = TestContext.Current.CancellationToken;
        var snapshots = await Task.WhenAll(Enumerable.Range(0, 32)
            .Select(_ => state.ResolveAsync(ct).AsTask()));
        var first = Assert.IsType<GatewayStateSnapshot>(snapshots[0]);
        Assert.Equal(id, first.Identity.ServerId);
        Assert.All(snapshots, snapshot => Assert.Same(first.Store, snapshot!.Store));
        canonical.Current = Guid.NewGuid();
        Assert.Null(await state.ResolveAsync(ct));
        canonical.Current = null;
        Assert.Null(await state.ResolveAsync(ct));
        canonical.Current = id;
        Assert.Same(first.Store, (await state.ResolveAsync(ct))!.Store);
        clock.Advance(TimeSpan.FromDays(367));
        Assert.Null(await state.ResolveAsync(ct));
    }

    [Fact]
    public void ExplicitPrivateIngressRejectsWildcardAndOtherListeners()
    {
        using var cert = Ingress.CreateLocalCertificate("https://127.0.0.1:8443", TimeProvider.System);
        var builder = WebApplication.CreateBuilder();
        Assert.Throws<ArgumentException>(() => builder.ConfigurePrivateMarbIngress(
            "https://127.0.0.1:8443", [IPAddress.Any], cert));
        Assert.Throws<ArgumentException>(() => builder.ConfigurePrivateMarbIngress(
            "https://127.0.0.1:0", [IPAddress.Loopback], cert));
        Assert.Throws<ArgumentException>(() => builder.ConfigurePrivateMarbIngress(
            "https://127.0.0.1:8443", [IPAddress.Parse("192.0.2.1")], cert));
        builder.Configuration["Kestrel:Endpoints:Unexpected:Url"] = "http://127.0.0.1:9000";
        Assert.Throws<InvalidOperationException>(() => builder.ConfigurePrivateMarbIngress(
            "https://127.0.0.1:8443", [IPAddress.Loopback], cert));
    }

    private static string LoopbackOrigin()
    {
        // Reserve a synthetic free port; no production listeners or firewall changes.
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        return $"https://127.0.0.1:{((IPEndPoint)reservation.LocalEndpoint).Port}";
    }

    private static HttpClient Client(string origin, string fingerprint)
    {
        var pin = Convert.FromHexString(fingerprint);
        var expected = new Uri(origin);
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
            ServerCertificateCustomValidationCallback = (request, certificate, _, _) =>
                request.RequestUri is { } uri && uri.Scheme == "https" &&
                uri.Host == expected.Host && uri.Port == expected.Port && certificate is not null &&
                CryptographicOperations.FixedTimeEquals(certificate.GetCertHash(HashAlgorithmName.SHA256), pin)
        };
        return new HttpClient(handler) { BaseAddress = expected, Timeout = TimeSpan.FromSeconds(10) };
    }

    [Fact(Skip = "Linux TLS loopback; native Windows certificate-store qualification is separate.", SkipUnless = nameof(Linux))]
    public async Task DirectKestrelServesExactLeafAndWrongPinSendsNoRequest()
    {
        var origin = LoopbackOrigin();
        using var cert = Ingress.CreateLocalCertificate(origin, TimeProvider.System);
        var pin = Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256));
        var builder = WebApplication.CreateBuilder();
        builder.ConfigurePrivateMarbIngress(origin, [IPAddress.Loopback], cert);
        await using var app = builder.Build();
        var requests = 0;
        app.MapGet("/synthetic", () => { Interlocked.Increment(ref requests); return Results.Ok(); });
        var ct = TestContext.Current.CancellationToken;
        await app.StartAsync(ct);
        try
        {
            using var wrong = Client(origin, new string('0', 64));
            await Assert.ThrowsAsync<HttpRequestException>(() => wrong.GetAsync("/synthetic", ct));
            Assert.Equal(0, Volatile.Read(ref requests));
            using var valid = Client(origin, pin);
            using var response = await valid.GetAsync("/synthetic", ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(1, Volatile.Read(ref requests));
        }
        finally { await app.StopAsync(ct); }
    }

    [Fact(Skip = "Requires fresh disposable PostgreSQL and Linux TLS; skipped is NOT acceptance.",
        SkipUnless = nameof(DisposableDatabase))]
    public async Task RealPairingApprovalReplayExpiryAndRevocation()
    {
        var connection = Environment.GetEnvironmentVariable("MARB_NETWORKING_TEST_CONNECTION") ??
            throw new InvalidOperationException("Disposable networking DB is required.");
        var settings = new NpgsqlConnectionStringBuilder(connection);
        if (!(settings.Database ?? "").StartsWith("marb_networking_test", StringComparison.Ordinal))
            throw new InvalidOperationException("Refusing non-disposable database.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        await using (var db = NpgsqlDataSource.Create(connection))
        await using (var check = db.CreateCommand("SELECT to_regnamespace('marb_core') IS NULL AND to_regnamespace('marb_identity') IS NULL"))
            Assert.True((bool)(await check.ExecuteScalarAsync(ct))!, "Database must be fresh.");

        var origin = LoopbackOrigin();
        var clock = new ManualClock();
        using var cert = Ingress.CreateLocalCertificate(origin, clock);
        var fingerprint = Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256)).ToLowerInvariant();
        await using var app = Program.Build(["--environment", "Production"],
            [new IdentityModule(), new NetworkingModule()], builder =>
            {
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
                    ["ConnectionStrings:Marb"] = connection, ["ConnectionStrings:MarbMigrations"] = null
                });
                builder.Services.AddSingleton<TimeProvider>(clock);
                builder.ConfigurePrivateMarbIngress(origin, [IPAddress.Loopback], cert);
            });
        await app.StartAsync(ct);
        using var client = Client(origin, fingerprint);
        try
        {
            var ready = false;
            for (var i = 0; i < 30 && !ready; i++)
            {
                using var response = await client.GetAsync("/health/ready", ct);
                ready = response.IsSuccessStatusCode;
                if (!ready) await Task.Delay(500, ct);
            }
            Assert.True(ready, "Core migrations did not become ready.");
            const string password = "Synthetic networking fixture password";
            var identity = app.Services.GetRequiredService<IdentityService>();
            _ = await identity.BootstrapAsync("Synthetic household", "owner", "Owner", password, ct);
            var owner = await JsonResponse<SessionTokens>(client, HttpMethod.Post, "/api/v1/auth/login",
                new { username = "owner", password, deviceName = "Owner fixture" }, null, HttpStatusCode.OK, ct);
            var server = await JsonResponse<JsonElement>(client, HttpMethod.Get, "/api/v1/server",
                null, owner.AccessToken, HttpStatusCode.OK, ct);
            var coreId = server.GetProperty("id").GetGuid();
            var network = await JsonResponse<JsonElement>(client, HttpMethod.Get, "/api/v1/network",
                null, owner.AccessToken, HttpStatusCode.OK, ct);
            Assert.Equal(coreId, network.GetProperty("serverId").GetGuid());
            Assert.Equal(fingerprint, network.GetProperty("fingerprint").GetString());

            var offer = await Offer(client, owner, ct);
            Assert.Equal(coreId, offer.ServerId);
            Assert.Equal(fingerprint, offer.Fingerprint);
            var route = $"/api/v1/pairing/offers/{offer.PairingId}";
            object ClaimBody(string pin) => new { serverId = offer.ServerId, fingerprint = pin,
                secret = offer.Secret, deviceName = "Phone fixture" };
            await Status(client, HttpMethod.Post, route + "/claim", ClaimBody(new string('f', 64)), null,
                HttpStatusCode.NotFound, ct);
            var claim = await JsonResponse<PairClaim>(client, HttpMethod.Post, route + "/claim",
                ClaimBody(fingerprint), null, HttpStatusCode.OK, ct);
            await Status(client, HttpMethod.Post, route + "/claim", ClaimBody(fingerprint), null,
                HttpStatusCode.NotFound, ct);
            var proof = new { claimSecret = claim.ClaimSecret };
            await Status(client, HttpMethod.Post, route + "/redeem", proof, null, HttpStatusCode.Conflict, ct);
            await Status(client, HttpMethod.Post, route + "/decision",
                new { approve = true, comparisonCode = claim.ComparisonCode + "0" }, owner.AccessToken,
                HttpStatusCode.Conflict, ct);
            await Status(client, HttpMethod.Post, route + "/decision",
                new { approve = true, comparisonCode = claim.ComparisonCode }, owner.AccessToken,
                HttpStatusCode.NoContent, ct);
            var paired = await JsonResponse<SessionTokens>(client, HttpMethod.Post, route + "/redeem",
                proof, null, HttpStatusCode.OK, ct);
            Assert.Equal(owner.UserId, paired.UserId);
            Assert.Equal(owner.HouseholdId, paired.HouseholdId);
            Assert.NotEqual(owner.DeviceId, paired.DeviceId);
            await Status(client, HttpMethod.Post, route + "/redeem", proof, null, HttpStatusCode.NotFound, ct);
            await Status(client, HttpMethod.Get, "/api/v1/network", null, paired.AccessToken, HttpStatusCode.OK, ct);
            var devices = await JsonResponse<DeviceInfo[]>(client, HttpMethod.Get, "/api/v1/devices",
                null, owner.AccessToken, HttpStatusCode.OK, ct);
            Assert.Contains(devices, device => device.DeviceId == paired.DeviceId);
            await Status(client, HttpMethod.Delete, $"/api/v1/devices/{paired.DeviceId}",
                null, owner.AccessToken, HttpStatusCode.NoContent, ct, Guid.NewGuid().ToString());
            await Status(client, HttpMethod.Get, "/api/v1/network", null, paired.AccessToken, HttpStatusCode.Unauthorized, ct);
            await Status(client, HttpMethod.Post, "/api/v1/auth/refresh",
                new { refreshToken = paired.RefreshToken }, null, HttpStatusCode.Unauthorized, ct);

            var expired = await Offer(client, owner, ct);
            clock.Advance(TimeSpan.FromMinutes(5));
            await Status(client, HttpMethod.Post, $"/api/v1/pairing/offers/{expired.PairingId}/claim",
                new { serverId = expired.ServerId, fingerprint, secret = expired.Secret, deviceName = "Expired fixture" },
                null, HttpStatusCode.NotFound, ct);
        }
        finally { await app.StopAsync(ct); }
    }

    private static Task<PairOffer> Offer(HttpClient client, SessionTokens owner, CancellationToken ct) =>
        JsonResponse<PairOffer>(client, HttpMethod.Post, "/api/v1/pairing/offers", null,
            owner.AccessToken, HttpStatusCode.OK, ct, Guid.NewGuid().ToString());

    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path,
        object? body, string? bearer, CancellationToken ct, string? key = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request, ct);
    }

    private static async Task<T> JsonResponse<T>(HttpClient client, HttpMethod method, string path,
        object? body, string? bearer, HttpStatusCode status, CancellationToken ct, string? key = null)
    {
        using var response = await Send(client, method, path, body, bearer, ct, key);
        Assert.Equal(status, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<T>(Json, ct);
        return result is null ? throw new InvalidOperationException("Expected JSON response.") : result;
    }

    private static async Task Status(HttpClient client, HttpMethod method, string path,
        object? body, string? bearer, HttpStatusCode expected, CancellationToken ct, string? key = null)
    {
        using var response = await Send(client, method, path, body, bearer, ct, key);
        Assert.Equal(expected, response.StatusCode);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan amount) => now += amount;
    }
}
