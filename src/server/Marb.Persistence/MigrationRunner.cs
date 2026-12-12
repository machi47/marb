using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Marb.Persistence;

/// Modules own their SQL and use namespaced, lexically ordered IDs (e.g. identity.001).
/// Scripts must be transactional and must not include COMMIT, external side effects or
/// user-supplied SQL. One database-wide transaction lock serializes application migrations.
public sealed record DatabaseMigration(string Id, string Sql, IReadOnlyList<string>? DependsOn=null);
public sealed class MigrationRunner(NpgsqlDataSource dataSource)
{
    public static DatabaseMigration CoreMigration()=>ReadCore("core.001","001_core.sql");
    public static DatabaseMigration IdempotencyMigration()=>ReadCore("core.002","002_idempotency.sql") with { DependsOn=["core.001"] };
    private static DatabaseMigration ReadCore(string id,string filename)
    {
        using var stream = typeof(MigrationRunner).Assembly.GetManifestResourceStream(
            "Marb.Persistence.Migrations."+filename) ?? throw new InvalidOperationException("Missing core migration.");
        using var reader = new StreamReader(stream);
        return new(id, reader.ReadToEnd());
    }

    public async Task ApplyAsync(IEnumerable<DatabaseMigration> migrations, CancellationToken ct)
    {
        var manifest=new Dictionary<string,DatabaseMigration>(StringComparer.Ordinal);
        foreach(var migration in migrations)
        {
            if(string.IsNullOrWhiteSpace(migration.Id) || migration.Id.Length>100 || string.IsNullOrWhiteSpace(migration.Sql))
                throw new InvalidOperationException("Invalid migration manifest.");
            if(manifest.TryGetValue(migration.Id,out var prior))
            {
                if(prior.Sql!=migration.Sql ||
                    !(prior.DependsOn??Array.Empty<string>()).Order(StringComparer.Ordinal)
                    .SequenceEqual((migration.DependsOn??Array.Empty<string>()).Order(StringComparer.Ordinal)))
                    throw new InvalidOperationException("Conflicting migration registrations.");
                continue;
            }
            manifest.Add(migration.Id,migration);
        }
        // Deterministic topological order; explicit cross-module dependencies are supported.
        var ordered=new List<DatabaseMigration>();
        var complete=new HashSet<string>(StringComparer.Ordinal);
        while(ordered.Count<manifest.Count)
        {
            var next=manifest.Values.OrderBy(v=>v.Id,StringComparer.Ordinal)
                .FirstOrDefault(v=>!complete.Contains(v.Id) &&
                    (v.DependsOn??Array.Empty<string>()).All(complete.Contains));
            if(next is null) throw new InvalidOperationException("Missing or cyclic migration dependency.");
            ordered.Add(next);complete.Add(next.Id);
        }
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var setup = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(742083190123);
            CREATE SCHEMA IF NOT EXISTS marb_core;
            CREATE TABLE IF NOT EXISTS marb_core.schema_migrations (
                id text PRIMARY KEY, sha256 text NOT NULL, applied_at timestamptz NOT NULL DEFAULT clock_timestamp()
            );
            """, conn, tx) { CommandTimeout = 60 })
            await setup.ExecuteNonQueryAsync(ct);

        foreach (var migration in ordered)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(migration.Sql)));
            await using var existing = new NpgsqlCommand(
                "SELECT sha256 FROM marb_core.schema_migrations WHERE id=@id", conn, tx);
            existing.Parameters.AddWithValue("id", migration.Id);
            var value = await existing.ExecuteScalarAsync(ct);
            if (value is string recorded)
            {
                if (recorded != hash) throw new InvalidOperationException("Migration checksum mismatch.");
                continue;
            }
            await using (var apply = new NpgsqlCommand(migration.Sql, conn, tx) { CommandTimeout = 60 })
                await apply.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO marb_core.schema_migrations(id,sha256) VALUES(@id,@hash)", conn, tx);
            record.Parameters.AddWithValue("id", migration.Id);
            record.Parameters.AddWithValue("hash", hash);
            await record.ExecuteNonQueryAsync(ct);
        }
        await using (var identity = new NpgsqlCommand("""
            INSERT INTO marb_core.server_identity(singleton,id) VALUES(true,@id)
            ON CONFLICT(singleton) DO NOTHING
            """, conn, tx))
        {
            identity.Parameters.AddWithValue("id", Guid.NewGuid());
            await identity.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }
}
