using System.Text.Json;
using Marb.Contracts;
using Npgsql;

namespace Marb.Persistence;

/// At-least-once delivery: deduplicate by event ID in consumers; stale acknowledgements rejected.
public sealed class PostgresOutbox(NpgsqlDataSource db) : IOutbox
{
    public async Task<OutboxMessage?> TryLeaseAsync(string topic,TimeSpan duration,CancellationToken ct)
    {
        Sql.Token(topic);Sql.LeaseDuration(duration);
        await using var cmd=db.CreateCommand("""
            WITH candidate AS (
              SELECT id FROM marb_core.outbox WHERE topic=@topic AND delivered_at IS NULL
              AND (lease_expires_at IS NULL OR lease_expires_at<=clock_timestamp())
              ORDER BY created_at,id FOR UPDATE SKIP LOCKED LIMIT 1
            )
            UPDATE marb_core.outbox o SET fence=fence+1,lease_expires_at=clock_timestamp()+@duration
            FROM candidate WHERE o.id=candidate.id RETURNING o.*
            """);
        cmd.Parameters.AddWithValue("topic",topic);cmd.Parameters.AddWithValue("duration",duration);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct)) return null;
        using var doc=JsonDocument.Parse(r.Text("payload"));
        return new(r.Uuid("id"),r.Text("topic"),r.Uuid("aggregate_id"),doc.RootElement.Clone(),
            r.Time("created_at"),r.Long("fence"),r.Time("lease_expires_at"));
    }
    public async Task<bool> AcknowledgeAsync(OutboxMessage message,CancellationToken ct)
    {
        await using var cmd=db.CreateCommand("""
            UPDATE marb_core.outbox SET delivered_at=clock_timestamp(),lease_expires_at=NULL
            WHERE id=@id AND fence=@fence AND delivered_at IS NULL AND lease_expires_at>clock_timestamp()
            """);
        cmd.Parameters.AddWithValue("id",message.Id);cmd.Parameters.AddWithValue("fence",message.Fence);
        return await cmd.ExecuteNonQueryAsync(ct)==1;
    }
}
