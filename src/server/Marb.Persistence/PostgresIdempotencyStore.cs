using System.Text;
using System.Text.Json;
using Marb.Contracts;
using Npgsql;
using NpgsqlTypes;

namespace Marb.Persistence;

/// Persist replay state before external operations. Expired pending work is ambiguous and
/// cannot automatically be acquired again; only a reconciler may advance its fence.
public sealed class PostgresIdempotencyStore(NpgsqlDataSource db) : IIdempotencyStore
{
    private static void Validate(IdempotencyRequest request,TimeSpan duration)
    {
        if(!request.Scope.IsValid || request.ActorId==Guid.Empty || request.Fingerprint is null ||
            request.Fingerprint.Length!=64 || !request.Fingerprint.All(Uri.IsHexDigit))
            throw new MarbException(400,"invalid_idempotency","Invalid idempotency scope or fingerprint.");
        Sql.Token(request.Operation);Sql.Token(request.Key);Sql.LeaseDuration(duration);
    }
    private static void Bind(NpgsqlCommand cmd,IdempotencyRequest request)
    {
        cmd.AddScope(request.Scope);cmd.Parameters.AddWithValue("actor",request.ActorId);
        cmd.Parameters.AddWithValue("operation",request.Operation);cmd.Parameters.AddWithValue("key",request.Key);
    }
    private const string KeyPredicate=Sql.Scope+" AND actor_id=@actor AND operation=@operation AND request_key=@key";
    private static async Task<IdempotencyDecision> ClaimAsync(NpgsqlConnection conn,NpgsqlTransaction tx,
        IdempotencyRequest request,TimeSpan duration,CancellationToken ct)
    {
        Validate(request,duration);
        await using(var insert=new NpgsqlCommand("""
            INSERT INTO marb_core.idempotency(id,household_id,scope_kind,scope_id,actor_id,operation,request_key,fingerprint,lease_expires_at)
            VALUES(@id,@household,@kind,@scope,@actor,@operation,@key,@fingerprint,clock_timestamp()+@duration)
            ON CONFLICT(household_id,scope_kind,scope_id,actor_id,operation,request_key) DO NOTHING
            RETURNING id,fence,lease_expires_at
            """,conn,tx))
        {
            Bind(insert,request);insert.Parameters.AddWithValue("id",Guid.NewGuid());
            insert.Parameters.AddWithValue("fingerprint",request.Fingerprint.ToUpperInvariant());
            insert.Parameters.AddWithValue("duration",duration);
            await using var r=await insert.ExecuteReaderAsync(ct);
            if(await r.ReadAsync(ct)) return new(IdempotencyState.Acquired,
                new(r.Uuid("id"),r.Long("fence"),r.Time("lease_expires_at")),null);
        }
        await using var existing=new NpgsqlCommand("""
            SELECT *,lease_expires_at>clock_timestamp() AS active FROM marb_core.idempotency WHERE
            """+" "+KeyPredicate+" FOR UPDATE",conn,tx);
        Bind(existing,request);
        await using var reader=await existing.ExecuteReaderAsync(ct);
        if(!await reader.ReadAsync(ct)||reader.Text("fingerprint")!=request.Fingerprint.ToUpperInvariant())
            throw new MarbException(409,"idempotency_conflict","The key was used with a different request.");
        if(!reader.IsDBNull(reader.GetOrdinal("response_status")))
            return new(IdempotencyState.Replay,null,new(reader.Int("response_status"),reader.OptionalText("response_json")));
        if(reader.Bool("active")) return new(IdempotencyState.InProgress,null,null);
        return new(IdempotencyState.RecoveryRequired,new(reader.Uuid("id"),reader.Long("fence"),
            reader.Time("lease_expires_at")),null);
    }
    public async Task<IdempotencyDecision> BeginAsync(IdempotencyRequest request,TimeSpan duration,CancellationToken ct)
    {
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        var decision=await ClaimAsync(conn,tx,request,duration,ct);
        await tx.CommitAsync(ct);
        return decision;
    }
    private static void ValidateResponse(ReplayResponse response)
    {
        if(response.StatusCode is <200 or >=500 || response.StatusCode is 401 or 403 ||
            (response.StatusCode==204)!=(response.JsonBody is null))
            throw new MarbException(400,"invalid_replay_response","Response is not eligible for replay.");
        if(response.JsonBody is { } body)
        {
            if(Encoding.UTF8.GetByteCount(body)>65536)
                throw new MarbException(413,"replay_too_large","Replay JSON exceeds 64 KiB.");
            try { using var document=JsonDocument.Parse(body); }
            catch(JsonException) { throw new MarbException(400,"invalid_replay_response","Replay body is not valid JSON."); }
        }
    }
    private static void BindLease(NpgsqlCommand cmd,IdempotencyLease lease)
    {
        cmd.Parameters.AddWithValue("id",lease.Id);cmd.Parameters.AddWithValue("fence",lease.Fence);
    }
    private const string Active="id=@id AND fence=@fence AND response_status IS NULL AND lease_expires_at>clock_timestamp()";
    private static async Task<bool> CompleteInTransactionAsync(NpgsqlConnection conn,NpgsqlTransaction? tx,
        IdempotencyLease lease,ReplayResponse response,CancellationToken ct)
    {
        ValidateResponse(response);
        await using var cmd=new NpgsqlCommand("""
            UPDATE marb_core.idempotency SET response_status=@status,response_json=@json,lease_expires_at=NULL,
                updated_at=clock_timestamp() WHERE
            """+" "+Active,conn,tx);
        BindLease(cmd,lease);cmd.Parameters.AddWithValue("status",response.StatusCode);
        cmd.Add("json",NpgsqlDbType.Text,response.JsonBody);
        return await cmd.ExecuteNonQueryAsync(ct)==1;
    }
    public async Task<bool> CompleteAsync(IdempotencyLease lease,ReplayResponse response,CancellationToken ct)
    {
        await using var conn=await db.OpenConnectionAsync(ct);
        return await CompleteInTransactionAsync(conn,null,lease,response,ct);
    }
    public async Task<bool> RenewAsync(IdempotencyLease lease,TimeSpan duration,CancellationToken ct)
    {
        Sql.LeaseDuration(duration);
        await using var cmd=db.CreateCommand("UPDATE marb_core.idempotency SET lease_expires_at=clock_timestamp()+@duration,updated_at=clock_timestamp() WHERE "+Active);
        BindLease(cmd,lease);cmd.Parameters.AddWithValue("duration",duration);
        return await cmd.ExecuteNonQueryAsync(ct)==1;
    }
    public async Task<IdempotencyLease?> RecoverAsync(IdempotencyLease expiredLease,TimeSpan duration,CancellationToken ct)
    {
        Sql.LeaseDuration(duration);
        await using var cmd=db.CreateCommand("""
            UPDATE marb_core.idempotency SET fence=fence+1,lease_expires_at=clock_timestamp()+@duration,updated_at=clock_timestamp()
            WHERE id=@id AND fence=@fence AND response_status IS NULL AND lease_expires_at<=clock_timestamp()
            RETURNING id,fence,lease_expires_at
            """);
        BindLease(cmd,expiredLease);cmd.Parameters.AddWithValue("duration",duration);
        return (await cmd.ReadAsync(r=>new IdempotencyLease(r.Uuid("id"),r.Long("fence"),r.Time("lease_expires_at")),ct)).SingleOrDefault();
    }

    /// Only for database-local effects. The callback and the replay response commit in
    /// the SAME transaction. Never use this for network/provider side effects.
    internal async Task<T> ExecuteAtomicAsync<T>(IdempotencyRequest request,
        Func<NpgsqlConnection,NpgsqlTransaction,CancellationToken,Task<T>> action,CancellationToken ct)
    {
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        var claim=await ClaimAsync(conn,tx,request,TimeSpan.FromMinutes(2),ct);
        if(claim.State==IdempotencyState.Replay)
        {
            if(claim.Response?.StatusCode!=200 || claim.Response.JsonBody is null)
                throw new MarbException(409,"idempotency_conflict","Stored response is incompatible.");
            var stored=JsonSerializer.Deserialize<T>(claim.Response.JsonBody,JsonSerializerOptions.Web);
            if(stored is null) throw new InvalidOperationException("Invalid stored response.");
            await tx.CommitAsync(ct);
            return stored;
        }
        if(claim.State!=IdempotencyState.Acquired)
            throw new MarbException(409,claim.State==IdempotencyState.InProgress?"idempotency_in_progress":"idempotency_recovery_required",
                "The original request must be resolved before retrying.");
        var value=await action(conn,tx,ct);
        var response=new ReplayResponse(200,JsonSerializer.Serialize(value,JsonSerializerOptions.Web));
        if(!await CompleteInTransactionAsync(conn,tx,claim.Lease!,response,ct))
            throw new MarbException(409,"idempotency_lease_lost","Request lease expired.");
        await tx.CommitAsync(ct);
        return value;
    }
}
