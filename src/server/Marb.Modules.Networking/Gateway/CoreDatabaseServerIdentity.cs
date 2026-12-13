using Npgsql;
using Microsoft.Extensions.DependencyInjection;

namespace Marb.Modules.Networking.Gateway;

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

