using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text;
using Marb.Core;
using Marb.Modules.Identity;
using Marb.Modules.Networking;
using Marb.Modules.Networking.Gateway;
using Marb.Networking;
using Marb.Persistence;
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
        await using var migration = NpgsqlDataSource.Create(connection);
        await using (var check = migration.CreateCommand("SELECT to_regnamespace('marb_core') IS NULL AND to_regnamespace('marb_identity') IS NULL AND to_regnamespace('marb_authorization') IS NULL AND to_regnamespace('marb_quotas') IS NULL"))
            Assert.True((bool)(await check.ExecuteScalarAsync(ct))!, "Database must be fresh.");

        var origin = LoopbackOrigin();
        var clock = new ManualClock();
        var root = Path.Combine(Path.GetTempPath(), "marb-networking-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var pfx = Path.Combine(root, "ingress.pfx");
        var secretFile = Path.Combine(root, "ingress-password");
        var runtimeFile = Path.Combine(root, "runtime-connection");
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var role = "marb_networking_fixture_" + Guid.NewGuid().ToString("N")[..16];
        var rolePassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var quotedRole = new NpgsqlCommandBuilder().QuoteIdentifier(role);
        var roleCreated = false;
        try
        {
            // Use the actual host certificate store and actual core module list.
            // No injected test principal, pairing authority, or gateway identity.
            var fingerprint = await IngressCertificateStore.CreateNewAsync(pfx, origin, secret, clock, ct);
            await WritePrivateAsync(secretFile, secret, ct);
            var values = new Dictionary<string, string?>
            {
                ["Marb:Modules:networking"] = "true",
                ["Marb:Modules:photos"] = "false",
                ["Marb:Modules:files"] = "false",
                ["Marb:Modules:media"] = "false",
                ["Marb:Modules:imports"] = "false",
                ["Marb:Modules:compression"] = "false",
                ["Marb:Modules:protection"] = "false",
                ["Marb:Modules:host"] = "false",
                ["Marb:Ingress:Origin"] = origin,
                ["Marb:Ingress:Addresses:0"] = "127.0.0.1",
                ["Marb:Ingress:CertificatePath"] = pfx,
                ["Marb:Ingress:PasswordFile"] = secretFile,
                // A deliberately absent local executable tests honest
                // unavailability using the real configured host adapter.
                ["Marb:Networking:TailscaleExecutablePath"] = Path.Combine(root, "tailscale")
            };
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var services = new ServiceCollection();
            services.AddSingleton(MigrationRunner.CoreMigration());
            services.AddSingleton(MigrationRunner.IdempotencyMigration());
            services.RegisterMarbModules(configuration, BuiltInModules.Create(configuration));
            Guid coreId;
            await using (var provider = services.BuildServiceProvider())
                coreId = await new MigrationRunner(migration).ApplyVerifiedAsync(
                    provider.GetServices<DatabaseMigration>(), true, null, ct);
            Assert.NotEqual(Guid.Empty, coreId);

            // The explicitly disposable PostgreSQL server is the only place we
            // create a fixture role. The gateway itself never receives DDL or
            // superuser credentials. Reuse the actual core/security grant code.
            await using (var create = migration.CreateCommand(
                "CREATE ROLE " + quotedRole +
                " LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD '" +
                rolePassword + "'"))
            {
                await create.ExecuteNonQueryAsync(ct);
                roleCreated = true;
            }
            await CoreDatabasePrivileges.GrantAsync(migration, coreId, role, ct);
            await SecurityDatabasePrivileges.GrantAsync(migration, coreId, role, ct);
            var runtime = new NpgsqlConnectionStringBuilder(connection)
            {
                Username = role, Password = rolePassword, Pooling = false
            };
            await WritePrivateAsync(runtimeFile, runtime.ConnectionString, ct);
            await using (var runtimeSource = NpgsqlDataSource.Create(runtime.ConnectionString))
            {
                await CoreDatabasePrivileges.VerifyRuntimeAsync(runtimeSource, coreId, ct);
                await SecurityDatabasePrivileges.VerifyRuntimeAsync(runtimeSource, coreId, ct);
            }
            values["Marb:Database:RuntimeConnectionFile"] = runtimeFile;
            values["Marb:Database:RuntimeOnly"] = "true";
            values["Marb:Database:ExpectedServerId"] = coreId.ToString("D");
            values["Marb:Ingress:ExpectedServerId"] = coreId.ToString("D");
            // Refuse ambient inline/migration settings rather than using them.
            values["ConnectionStrings:Marb"] = null;
            values["ConnectionStrings:MarbMigrations"] = null;
            values["Marb:Database:MigrationConnectionFile"] = null;

            WebApplication Build() => Program.Build(["--environment", "Production"],
                configure: builder =>
                {
                    builder.Configuration.AddInMemoryCollection(values);
                    builder.Services.AddSingleton<TimeProvider>(clock);
                });
            SessionTokens owner;
            SessionTokens paired;
            PairOffer pending;
            const string password = "Synthetic networking fixture password";
            await using (var app = Build())
            {
                await app.StartAsync(ct);
                try
                {
                    using var client = Client(origin, fingerprint);
                    await ReadyAsync(client, ct);
                    Assert.IsType<TailscaleProbe>(app.Services.GetRequiredService<INetworkPathProbe>());
                    var identity = app.Services.GetRequiredService<IdentityService>();
                    _ = await identity.BootstrapOnServerAsync(coreId, "Synthetic household",
                        "owner", "Owner", password, ct);
                    owner = await JsonResponse<SessionTokens>(client, HttpMethod.Post, "/api/v1/auth/login",
                        new { username = "owner", password, deviceName = "Owner fixture" }, null, HttpStatusCode.OK, ct);
                    await AssertIdentityAsync(client, owner.AccessToken, coreId, fingerprint, ct);
                    var path = await JsonResponse<NetworkPathSnapshot>(client, HttpMethod.Get,
                        "/api/v1/network/path", null, owner.AccessToken, HttpStatusCode.OK, ct);
                    Assert.Equal("unknown", path.Path);
                    Assert.Equal("unavailable", path.State);
                    await Status(client, HttpMethod.Get, "/api/v1/network/path", null, null,
                        HttpStatusCode.Unauthorized, ct);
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
                    paired = await JsonResponse<SessionTokens>(client, HttpMethod.Post, route + "/redeem",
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

                    // A still-live owner's refresh rotation and exact logout/revocation
                    // behavior must work with the production restricted runtime role.
                    var rotated = await JsonResponse<SessionTokens>(client, HttpMethod.Post, "/api/v1/auth/refresh",
                        new { refreshToken = owner.RefreshToken }, null, HttpStatusCode.OK, ct);
                    Assert.Equal(owner.UserId, rotated.UserId);
                    Assert.Equal(owner.SessionId, rotated.SessionId);
                    Assert.NotEqual(owner.RefreshToken, rotated.RefreshToken);
                    await Status(client, HttpMethod.Get, "/api/v1/network", null, owner.AccessToken, HttpStatusCode.Unauthorized, ct);
                    owner = rotated;

                    var expired = await Offer(client, owner, ct);
                    clock.Advance(TimeSpan.FromMinutes(5));
                    await Status(client, HttpMethod.Post, $"/api/v1/pairing/offers/{expired.PairingId}/claim",
                        new { serverId = expired.ServerId, fingerprint, secret = expired.Secret, deviceName = "Expired fixture" },
                        null, HttpStatusCode.NotFound, ct);
                    pending = await Offer(client, owner, ct);
                }
                finally { await app.StopAsync(ct); }
            }

            // Same protected certificate file, runtime-only database and UUID,
            // but a fresh process-local pairing store and no bootstrap replay.
            await using (var restarted = Build())
            {
                await restarted.StartAsync(ct);
                try
                {
                    using var client = Client(origin, fingerprint);
                    await ReadyAsync(client, ct);
                    await AssertIdentityAsync(client, owner.AccessToken, coreId, fingerprint, ct);
                    await Status(client, HttpMethod.Get, "/api/v1/network", null, paired.AccessToken,
                        HttpStatusCode.Unauthorized, ct);
                    await Status(client, HttpMethod.Post, $"/api/v1/pairing/offers/{pending.PairingId}/claim",
                        new { serverId = coreId, fingerprint, secret = pending.Secret, deviceName = "Old fixture" },
                        null, HttpStatusCode.NotFound, ct);
                    var fresh = await Offer(client, owner, ct);
                    Assert.NotEqual(pending.PairingId, fresh.PairingId);
                    await Status(client, HttpMethod.Post, "/api/v1/auth/logout", null, owner.AccessToken,
                        HttpStatusCode.NoContent, ct);
                    await Status(client, HttpMethod.Get, "/api/v1/network", null, owner.AccessToken,
                        HttpStatusCode.Unauthorized, ct);
                    await Status(client, HttpMethod.Post, "/api/v1/auth/refresh",
                        new { refreshToken = owner.RefreshToken }, null, HttpStatusCode.Unauthorized, ct);
                }
                finally { await restarted.StopAsync(ct); }
            }
        }
        finally
        {
            // Only the randomly named disposable fixture role created above;
            // no household data or production role is removed.
            try
            {
                if (roleCreated)
                {
                    await using var cleanup = migration.CreateCommand(
                        "DROP OWNED BY " + quotedRole + "; DROP ROLE " + quotedRole);
                    cleanup.CommandTimeout = 10;
                    await cleanup.ExecuteNonQueryAsync(CancellationToken.None);
                }
            }
            finally { Directory.Delete(root, recursive: true); }
        }
    }

    private static async Task WritePrivateAsync(string path, string value, CancellationToken ct)
    {
        var bytes = new UTF8Encoding(false, true).GetBytes(value);
        try
        {
            await using var stream = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
            await stream.WriteAsync(bytes, ct);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static async Task ReadyAsync(HttpClient client, CancellationToken ct)
    {
        for (var i = 0; i < 40; i++)
        {
            using var response = await client.GetAsync("/health/ready", ct);
            if (response.IsSuccessStatusCode) return;
            await Task.Delay(500, ct);
        }
        Assert.Fail("Runtime-only gateway did not verify its database.");
    }

    private static async Task AssertIdentityAsync(HttpClient client, string bearer,
        Guid coreId, string fingerprint, CancellationToken ct)
    {
        var server = await JsonResponse<JsonElement>(client, HttpMethod.Get, "/api/v1/server",
            null, bearer, HttpStatusCode.OK, ct);
        var network = await JsonResponse<JsonElement>(client, HttpMethod.Get, "/api/v1/network",
            null, bearer, HttpStatusCode.OK, ct);
        Assert.Equal(coreId, server.GetProperty("id").GetGuid());
        Assert.Equal(coreId, network.GetProperty("serverId").GetGuid());
        Assert.Equal(fingerprint, network.GetProperty("fingerprint").GetString());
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
