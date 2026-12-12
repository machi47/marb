using System.Net;
using System.Security.Cryptography.X509Certificates;
using Marb.Contracts;
using Marb.Networking;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Marb.Modules.Networking.Gateway;

/// <summary>One actual TLS leaf bound by the host; UUID comes from core after
/// migrations, never from an arbitrary client or new networking UUID.</summary>
public sealed record GatewayTlsBinding(Uri Origin, X509Certificate2 Certificate, Guid? ExpectedServerId)
{
    public override string ToString() => "GatewayTlsBinding [redacted]";
}

public static class PrivateGatewayIngress
{
    /// <summary>Explicit direct Kestrel ingress. Host calls from Program.Build's
    /// configure hook, retains certificate for host lifetime, and applies firewall.
    /// No forwarded-header trust, wildcard/public bind, HTTP or extra configured
    /// Kestrel endpoints. No separate provider listener is opened by this adapter.
    /// Use distinct, host-owned keys for independent household instances.</summary>
    public static void ConfigurePrivateMarbIngress(this WebApplicationBuilder builder,
        string origin, IEnumerable<IPAddress> addresses, X509Certificate2 certificate,
        Guid? expectedServerId = null)
    {
        var uri = GatewayIdentity.ValidateOrigin(origin);
        var bind = addresses.Distinct().ToArray();
        if (bind.Length is < 1 or > 16 || bind.Any(a =>
            !IPAddress.IsLoopback(a) && !Ingress.IsLocalAddress(a)))
            throw new ArgumentException("Explicit private interface addresses are required.");
        if (expectedServerId == Guid.Empty || !certificate.HasPrivateKey)
            throw new ArgumentException("Valid host ingress identity is required.");
        if (builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any())
            throw new InvalidOperationException("Separate configured Kestrel endpoints are not allowed.");
        if (builder.Services.Any(x => x.ServiceType == typeof(GatewayTlsBinding)))
            throw new InvalidOperationException("Ingress is already configured.");
        // Validate the real leaf's validity before configuring any socket.
        var now = TimeProvider.System.GetUtcNow().UtcDateTime;
        if (certificate.NotBefore.ToUniversalTime() > now || certificate.NotAfter.ToUniversalTime() <= now)
            throw new ArgumentException("Ingress certificate expired or not yet valid.");
        builder.Services.AddSingleton(new GatewayTlsBinding(uri, certificate, expectedServerId));
        builder.WebHost.ConfigureKestrel(options =>
        {
            foreach (var address in bind)
                options.Listen(address, uri.Port, listen => listen.UseHttps(certificate));
        });
    }
}

/// <summary>Reads the exact core identity table used by /api/v1/server.
/// Interface allows core to supply an equivalent compiled accessor when
/// accepted; this adapter neither creates nor changes any core data.</summary>
public interface ICanonicalServerIdentity
{
    ValueTask<Guid?> ReadAsync(CancellationToken cancellation);
}

public sealed class CoreDatabaseServerIdentity(IServiceProvider services) : ICanonicalServerIdentity
{
    public async ValueTask<Guid?> ReadAsync(CancellationToken cancellation)
    {
        var source = services.GetService<NpgsqlDataSource>();
        if (source is null) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var cmd = source.CreateCommand("SELECT id FROM marb_core.server_identity WHERE singleton=true");
            cmd.CommandTimeout = 2;
            return await cmd.ExecuteScalarAsync(deadline.Token) is Guid id && id != Guid.Empty ? id : null;
        }
        catch (Exception e) when (!cancellation.IsCancellationRequested &&
            e is NpgsqlException or TimeoutException or OperationCanceledException)
        { return null; }
    }
}

public sealed record GatewayStateSnapshot(GatewayIdentity Identity, PairingStore Store);

/// <summary>One ephemeral pairing store per running gateway. Validate against
/// canonical core UUID on every protected networking/bootstrap operation.
/// A database identity change or certificate expiry fails closed; never
/// silently substitute another household or refresh pending offers.</summary>
public sealed class GatewayState(IServiceProvider services, ICanonicalServerIdentity canonical, TimeProvider clock)
{
    private readonly object gate = new();
    private GatewayStateSnapshot? snapshot;
    public async ValueTask<GatewayStateSnapshot?> ResolveAsync(CancellationToken cancellation)
    {
        var configured = services.GetService<GatewayIdentity>();
        var binding = services.GetService<GatewayTlsBinding>();
        if (configured is null && binding is null) return null;
        if (configured is not null && binding is not null) return null; // ambiguous authority
        var id = await canonical.ReadAsync(cancellation);
        if (id is null || id == Guid.Empty) return null;
        if (configured is not null && configured.ServerId != id ||
            binding?.ExpectedServerId is Guid expected && expected != id) return null;
        lock (gate)
        {
            if (snapshot is not null)
                return snapshot.Identity.ServerId == id && snapshot.Identity.ValidUntil > clock.GetUtcNow()
                    ? snapshot : null;
            try
            {
                var identity = configured ?? new GatewayIdentity(id.Value, binding!.Origin.AbsoluteUri,
                    binding.Certificate, clock);
                if (identity.ValidUntil <= clock.GetUtcNow()) return null;
                return snapshot = new(identity, new PairingStore(identity, clock));
            }
            catch (ArgumentException) { return null; }
        }
    }
}
