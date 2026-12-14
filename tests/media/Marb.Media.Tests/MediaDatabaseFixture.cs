using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Marb.Contracts;
using Marb.Core;
using Marb.Modules.Authorization;
using Marb.Modules.Identity;
using Marb.Modules.Imports;
using Marb.Modules.Media;
using Marb.Modules.Quotas;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace Marb.Media.Tests;

/// Real disposable database, actual gateway modules and real TLS. The only
/// fixture-specific pieces are a locally generated certificate/key directory
/// and synthetic account provisioning. No replacement principal/authorizer.
internal sealed class MediaDatabaseFixture : IAsyncDisposable
{
    public static bool Requested => OperatingSystem.IsLinux() &&
        Environment.GetEnvironmentVariable("MARB_CI_EPHEMERAL_DB") == "1";
    private readonly Process database;
    private readonly Task<string> diagnostics;
    private readonly X509Certificate2 tlsCertificate, keyCertificate;
    private readonly string root;
    public WebApplication App { get; }
    public Uri Origin { get; }
    public Principal A { get; }
    public Principal B { get; }
    public SessionTokens ASession { get; }
    public SessionTokens BSession { get; }
    public string ImportRoot => Path.Combine(root, "imports");
    public OwnerScope AScope => new(A.HouseholdId, ScopeKind.PrivateUser, A.UserId);
    public OwnerScope BScope => new(B.HouseholdId, ScopeKind.PrivateUser, B.UserId);
    private const string Password = "synthetic Marb media fixture password 1";

    private MediaDatabaseFixture(Process database, Task<string> diagnostics, X509Certificate2 tls,
        X509Certificate2 key, string root, WebApplication app, Uri origin,
        Principal a, Principal b, SessionTokens aSession, SessionTokens bSession)
    {
        this.database = database; this.diagnostics = diagnostics; tlsCertificate = tls; keyCertificate = key;
        this.root = root; App = app; Origin = origin; A = a; B = b; ASession = aSession; BSession = bSession;
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "tests/media/database_fixture.py")) &&
                File.Exists(Path.Combine(dir.FullName, "build/postgres_fixture.py"))) return dir.FullName;
        throw new InvalidOperationException("Media test repository fixture helper is unavailable.");
    }
    private static X509Certificate2 Certificate()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(2));
    }
    public static async Task<MediaDatabaseFixture> StartAsync(CancellationToken ct,
        string? providerOrigin = null, Guid? providerServer = null)
    {
        if (!Requested) throw new InvalidOperationException("Disposable Linux PostgreSQL opt-in required.");
        var psi = new ProcessStartInfo("python3") { UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = RepositoryRoot() };
        psi.ArgumentList.Add("-B"); psi.ArgumentList.Add("tests/media/database_fixture.py");
        var process = Process.Start(psi) ?? throw new InvalidOperationException("Disposable PostgreSQL helper unavailable.");
        var diagnostics = process.StandardError.ReadToEndAsync();
        var root = Directory.CreateTempSubdirectory("marb-media-db-").FullName;
        X509Certificate2? tls = null, key = null;
        WebApplication? app = null;
        try
        {
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            setup.CancelAfter(TimeSpan.FromMinutes(5));
            var connection = await process.StandardOutput.ReadLineAsync(setup.Token);
            if (string.IsNullOrWhiteSpace(connection)) throw new InvalidOperationException("Disposable PostgreSQL fixture did not start.");
            var parsed = new NpgsqlConnectionStringBuilder(connection);
            if (parsed.Host != "127.0.0.1" || parsed.Database is null ||
                !parsed.Database.StartsWith("marb_security_test_media_", StringComparison.Ordinal))
                throw new InvalidOperationException("Refusing non-disposable PostgreSQL fixture.");
            await using (var source = NpgsqlDataSource.Create(connection))
            await using (var check = source.CreateCommand("SELECT to_regnamespace('marb_core') IS NULL AND to_regnamespace('marb_identity') IS NULL"))
                Assert.True((bool)(await check.ExecuteScalarAsync(setup.Token))!, "Database must be fresh.");

            var keys = Path.Combine(root, "provider-keys");
            var locators = Path.Combine(root, "locator-keys");
            var imports = Path.Combine(root, "imports");
            foreach (var dir in new[] { keys, locators, imports })
                Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            tls = Certificate(); key = Certificate();
            var cipher = DataProtectionCredentialCipher.WithCertificate(keys, key);
            var locatorProvider = ProtectedKeyRing.CreateCertificateProvider(locators, key, applicationName:"Marb.Gateway.v1");
            var tlsCert = tls;
            app = Program.Build(["--environment", "Production"], [new IdentityModule(), new AuthorizationModule(),
                new QuotaModule(), new MediaModule(), new ImportModule()], builder =>
            {
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
                    ["ConnectionStrings:Marb"] = connection, ["ConnectionStrings:MarbMigrations"] = null,
                    ["Marb:Database:RuntimeOnly"] = "false",
                    ["Marb:Quotas:Enabled"] = "true", ["Marb:Quotas:VolumeRoot"] = "/",
                    ["Marb:Quotas:MinimumFreeBytes"] = "0", ["Marb:Quotas:MaxOutstandingPerScope"] = "64",
                    ["Marb:Imports:Enabled"] = "false", ["Marb:Imports:Root"] = imports,
                    ["Marb:Media:Enabled"] = (providerOrigin is not null).ToString(),
                    ["Marb:Media:BaseUrl"] = providerOrigin,
                    ["Marb:Media:ExpectedServerId"] = providerServer?.ToString("D")
                });
                builder.Services.AddSingleton<IProviderCredentialCipher>(cipher);
                builder.Services.AddSingleton<IDataProtectionProvider>(locatorProvider);
                builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.UseHttps(tlsCert)));
            });
            await app.StartAsync(setup.Token);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var origin = new Uri(address);
            using var client = CreateClient(origin, tls);
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(setup.Token);
            ready.CancelAfter(TimeSpan.FromSeconds(90));
            while (true)
            {
                using var response = await client.GetAsync("/health/ready", ready.Token);
                if (response.IsSuccessStatusCode) break;
                await Task.Delay(250, ready.Token);
            }
            var sourceDb = app.Services.GetRequiredService<NpgsqlDataSource>();
            Guid serverId;
            await using (var command = sourceDb.CreateCommand("SELECT id FROM marb_core.server_identity WHERE singleton=true"))
                serverId = (Guid)(await command.ExecuteScalarAsync(setup.Token))!;
            var identity = app.Services.GetRequiredService<IdentityService>();
            await identity.BootstrapOnServerAsync(serverId, "Media fixture", "media-owner", "Owner", Password, setup.Token);
            var sessionA = await LoginAsync(client, "media-owner", setup.Token);
            var a = await identity.AuthenticateAsync(sessionA.AccessToken, setup.Token) ?? throw new InvalidOperationException("Fixture login failed.");
            var invite = await identity.CreateInviteAsync(a, "member", Guid.NewGuid(), setup.Token);
            await identity.RedeemInviteAsync(invite.Code, "media-member", "Member", Password, IPAddress.Loopback, setup.Token);
            var sessionB = await LoginAsync(client, "media-member", setup.Token);
            var b = await identity.AuthenticateAsync(sessionB.AccessToken, setup.Token) ?? throw new InvalidOperationException("Fixture login failed.");
            return new(process, diagnostics, tls, key, root, app, origin, a, b, sessionA, sessionB);
        }
        catch
        {
            if (app is not null) await app.DisposeAsync();
            tls?.Dispose(); key?.Dispose();
            try { await StopDatabaseAsync(process, diagnostics); }
            finally { Directory.Delete(root, recursive:true); }
            throw;
        }
    }

    private static async Task<SessionTokens> LoginAsync(HttpClient client, string name, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync("/api/v1/auth/login",
            new IdentityModule.LoginRequest(name, Password, "media fixture"), ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<SessionTokens>(cancellationToken:ct)
            ?? throw new InvalidOperationException("Fixture token response missing.");
    }
    private static HttpClient CreateClient(Uri origin, X509Certificate2 cert, string? bearer = null)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
            ServerCertificateCustomValidationCallback = (_,presented,_,_) => presented is not null &&
                CryptographicOperations.FixedTimeEquals(cert.GetCertHash(HashAlgorithmName.SHA256),
                    presented.GetCertHash(HashAlgorithmName.SHA256)) };
        var result = new HttpClient(handler) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(45) };
        if (bearer is not null) result.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return result;
    }
    public HttpClient ClientA() => CreateClient(Origin, tlsCertificate, ASession.AccessToken);
    public HttpClient ClientB() => CreateClient(Origin, tlsCertificate, BSession.AccessToken);
    public HttpClient Anonymous() => CreateClient(Origin, tlsCertificate);

    public async Task BindAsync(Guid providerA, string tokenA, Dictionary<Guid, ScopeKind> viewsA,
        Guid providerB, string tokenB, Dictionary<Guid, ScopeKind> viewsB, CancellationToken ct)
    {
        await using var scope = App.Services.CreateAsyncScope();
        var bindings = scope.ServiceProvider.GetRequiredService<ProviderCredentialStore>();
        await bindings.StoreAsync(A, AScope, "jellyfin", providerA.ToString("N"), tokenA, ct);
        await bindings.StoreAsync(A, BScope, "jellyfin", providerB.ToString("N"), tokenB, ct);
        // Explicit fixture provisioning before any media requests; actual
        // credentials and authorization remain owned by the real modules.
        var options = App.Services.GetRequiredService<IOptionsMonitor<MediaOptions>>().CurrentValue;
        options.Accounts[A.UserId.ToString("D")] = new() { HouseholdId = A.HouseholdId, UserId = providerA, Libraries = viewsA };
        options.Accounts[B.UserId.ToString("D")] = new() { HouseholdId = B.HouseholdId, UserId = providerB, Libraries = viewsB };
    }

    private static async Task StopDatabaseAsync(Process process, Task<string> diagnostics)
    {
        try
        {
            process.StandardInput.Close();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(70));
            try { await process.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree:true); } catch (InvalidOperationException) { }
                throw new InvalidOperationException("Disposable PostgreSQL fixture cleanup timed out.");
            }
            await diagnostics;
            if (process.ExitCode != 0) throw new InvalidOperationException("Disposable PostgreSQL helper failed.");
        }
        finally { process.Dispose(); }
    }
    public async ValueTask DisposeAsync()
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            await App.StopAsync(deadline.Token);
        }
        finally
        {
            try { await App.DisposeAsync(); }
            finally
            {
                tlsCertificate.Dispose(); keyCertificate.Dispose();
                try { await StopDatabaseAsync(database, diagnostics); }
                finally { Directory.Delete(root, recursive:true); }
            }
        }
    }
}
