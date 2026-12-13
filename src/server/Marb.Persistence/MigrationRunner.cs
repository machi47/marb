using System.Data;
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

    private static IReadOnlyList<DatabaseMigration> Order(IEnumerable<DatabaseMigration> migrations)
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
        return ordered;
    }
    private static string Hash(DatabaseMigration migration)=>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(migration.Sql)));

    // Backward-compatible managed development mode.
    public async Task ApplyAsync(IEnumerable<DatabaseMigration> migrations,CancellationToken ct)=>
        _=await ApplyCoreAsync(migrations,false,null,false,ct);

    // Host-local operator: explicit fresh database or exact existing server UUID.
    // Validate under the SAME transaction advisory lock before any DDL.
    public Task<Guid> ApplyVerifiedAsync(IEnumerable<DatabaseMigration> migrations,bool requireFresh,
        Guid? expectedServerId,CancellationToken ct)
    {
        if(requireFresh==expectedServerId.HasValue || expectedServerId==Guid.Empty)
            throw new ArgumentException("Select a fresh database or an exact server identity.");
        return ApplyCoreAsync(migrations,requireFresh,expectedServerId,true,ct);
    }
    private async Task<Guid> ApplyCoreAsync(IEnumerable<DatabaseMigration> migrations,bool requireFresh,
        Guid? expectedServerId,bool strict,CancellationToken ct)
    {
        var ordered=Order(migrations);
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using(var gate=new NpgsqlCommand("SELECT pg_advisory_xact_lock(742083190123)",conn,tx){CommandTimeout=60})
            await gate.ExecuteNonQueryAsync(ct);
        if(requireFresh)
        {
            await using var absent=new NpgsqlCommand("SELECT to_regnamespace('marb_core') IS NULL",conn,tx);
            if(await absent.ExecuteScalarAsync(ct) is not true)
                throw new InvalidOperationException("Fresh database already contains Marb core schema.");
        }
        if(expectedServerId.HasValue && await ReadIdentityAsync(conn,tx,ct)!=expectedServerId.Value)
            throw new InvalidOperationException("Database server identity does not match.");
        await using (var setup = new NpgsqlCommand("""
            CREATE SCHEMA IF NOT EXISTS marb_core;
            CREATE TABLE IF NOT EXISTS marb_core.schema_migrations (
                id text PRIMARY KEY, sha256 text NOT NULL, applied_at timestamptz NOT NULL DEFAULT clock_timestamp()
            );
            """, conn, tx) { CommandTimeout = 60 })
            await setup.ExecuteNonQueryAsync(ct);

        if(strict)
        {
            var applied=await ReadAppliedAsync(conn,tx,ct);
            var known=ordered.ToDictionary(x=>x.Id,StringComparer.Ordinal);
            if(applied.Any(x=>!known.TryGetValue(x.Key,out var script)||Hash(script)!=x.Value))
                throw new InvalidOperationException("Database contains an unknown or changed migration.");
        }
        foreach (var migration in ordered)
        {
            var hash = Hash(migration);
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
        var id=await ReadIdentityAsync(conn,tx,ct);
        await tx.CommitAsync(ct);
        return id;
    }

    /// Runtime-only startup: exact checksum manifest, read-only transaction and
    /// stable server identity. No DDL, INSERT, or migration credential required.
    public async Task<Guid> VerifyRuntimeAsync(IEnumerable<DatabaseMigration> migrations,Guid expectedServerId,CancellationToken ct)
    {
        if(expectedServerId==Guid.Empty) throw new ArgumentException("Expected server identity is required.");
        var expected=Order(migrations).ToDictionary(x=>x.Id,Hash,StringComparer.Ordinal);
        await using var conn=await dataSource.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct);
        await using(var readOnly=new NpgsqlCommand("SET TRANSACTION READ ONLY",conn,tx))
            await readOnly.ExecuteNonQueryAsync(ct);
        var applied=await ReadAppliedAsync(conn,tx,ct);
        if(applied.Count!=expected.Count || applied.Any(x=>!expected.TryGetValue(x.Key,out var hash)||hash!=x.Value))
            throw new InvalidOperationException("Database migration manifest does not match the executable.");
        var id=await ReadIdentityAsync(conn,tx,ct);
        if(id!=expectedServerId) throw new InvalidOperationException("Database server identity does not match.");
        await tx.CommitAsync(ct);
        return id;
    }
    internal static async Task<Guid> ReadIdentityAsync(NpgsqlConnection conn,NpgsqlTransaction? tx,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("SELECT id FROM marb_core.server_identity WHERE singleton=true",conn,tx);
        return await cmd.ExecuteScalarAsync(ct) is Guid id && id!=Guid.Empty?id:
            throw new InvalidOperationException("Core server identity is missing.");
    }
    private static async Task<Dictionary<string,string>> ReadAppliedAsync(NpgsqlConnection conn,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("SELECT id,sha256 FROM marb_core.schema_migrations",conn,tx);
        await using var rows=await cmd.ExecuteReaderAsync(ct);
        var applied=new Dictionary<string,string>(StringComparer.Ordinal);
        while(await rows.ReadAsync(ct))
        {
            if(applied.Count>=10000) throw new InvalidOperationException("Migration manifest exceeds its safety limit.");
            applied.Add(rows.GetString(0),rows.GetString(1));
        }
        return applied;
    }
}
