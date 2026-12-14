using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Marb.Modules.Networking;
using Marb.Modules.Networking.Gateway;
using Marb.Networking;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Marb.Networking.Tests.IngressQualification;

public sealed class IngressTests
{
    public static bool Linux => OperatingSystem.IsLinux();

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
        using var cert = global::Marb.Networking.Ingress.CreateLocalCertificate("https://127.0.0.1:8443", clock);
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
        // Ordinary DB outage can recover without creating another store.
        canonical.Current = null;
        Assert.Null(await state.ResolveAsync(ct));
        canonical.Current = id;
        Assert.Same(first.Store, (await state.ResolveAsync(ct))!.Store);
        // Definite different UUID is irreversible for the running instance.
        var owner = new PairOwner(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var offer = first.Store.Create(owner, "old-offer");
        canonical.Current = Guid.NewGuid();
        Assert.Null(await state.ResolveAsync(ct));
        Assert.Equal("pairing_identity_changed", Assert.Throws<PairingFault>(() => first.Store.Inspect(owner, offer.PairingId)).Code);
        Assert.Equal("pairing_identity_changed", Assert.Throws<PairingFault>(() => first.Store.Create(owner, "stale-caller")).Code);
        canonical.Current = id;
        Assert.Null(await state.ResolveAsync(ct));
        // Explicit controlled restart creates a fresh store; expiry still fails.
        var restarted = new GatewayState(services, canonical, clock);
        Assert.NotSame(first.Store, (await restarted.ResolveAsync(ct))!.Store);
        clock.Advance(TimeSpan.FromDays(367));
        Assert.Null(await restarted.ResolveAsync(ct));
    }

    [Fact]
    public void ExplicitPrivateIngressRejectsWildcardAndOtherListeners()
    {
        using var cert = global::Marb.Networking.Ingress.CreateLocalCertificate("https://127.0.0.1:8443", TimeProvider.System);
        var builder = WebApplication.CreateBuilder();
        Assert.Throws<ArgumentException>((Action)(() => { builder.ConfigurePrivateMarbIngress(
            "https://127.0.0.1:8443", [IPAddress.Any], cert); }));
        Assert.Throws<ArgumentException>((Action)(() => { builder.ConfigurePrivateMarbIngress(
            "https://127.0.0.1:0", [IPAddress.Loopback], cert); }));
        Assert.Throws<ArgumentException>((Action)(() => { builder.ConfigurePrivateMarbIngress(
            "https://127.0.0.1:8443", [IPAddress.Parse("192.0.2.1")], cert); }));
        builder.Configuration["Kestrel:Endpoints:Unexpected:Url"] = "http://127.0.0.1:9000";
        Assert.Throws<InvalidOperationException>((Action)(() => { builder.ConfigurePrivateMarbIngress(
            "https://127.0.0.1:8443", [IPAddress.Loopback], cert); }));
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
        using var cert = global::Marb.Networking.Ingress.CreateLocalCertificate(origin, TimeProvider.System);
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

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan amount) => now += amount;
    }
}
