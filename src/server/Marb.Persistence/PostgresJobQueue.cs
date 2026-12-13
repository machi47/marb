using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Marb.Contracts;
using Npgsql;
using NpgsqlTypes;

namespace Marb.Persistence;

public sealed class PostgresJobQueue(NpgsqlDataSource db,IJobExecutionGate? gate=null) : IJobQueue, IJobRequestLookup
{
    private Task<bool> ReadyAsync(CancellationToken ct)=>gate?.IsReadyAsync(ct)??Task.FromResult(true);
    private async Task RequireReadyAsync(CancellationToken ct)
    {
        if(!await ReadyAsync(ct))
            throw new MarbException(503,"core_not_ready","Core persistence is not ready.");
    }

    private static Job Read(NpgsqlDataReader r) => new(r.Uuid("id"),r.Text("type"),r.ReadScope(),
        Enum.Parse<JobState>(r.Text("state")),r.Int("attempt"),
        r.IsDBNull(r.GetOrdinal("progress")) ? null : r.GetDouble(r.GetOrdinal("progress")),
        r.Time("created_at"),r.Time("updated_at"),r.OptionalText("safe_error_code"),r.Bool("cancellation_requested"));

    private static (string Payload,string Hash) Describe(JobRequest request)
    {
        Sql.Token(request.Type);
        Sql.Token(request.IdempotencyKey);
        if (request.MaxAttempts is < 1 or > 20 || request.Payload.ValueKind == JsonValueKind.Undefined)
            throw new MarbException(400,"invalid_job","Invalid job request.");
        var payload = request.Payload.GetRawText();
        if (Encoding.UTF8.GetByteCount(payload)>65536)
            throw new MarbException(413,"job_payload_too_large","Job metadata exceeds 64 KiB.");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            request.MaxAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture)+"\n"+payload)));
        return (payload,hash);
    }

    public async Task<Job> EnqueueAsync(JobRequest request, CancellationToken ct)
    {
        await RequireReadyAsync(ct);
        var (payload,hash)=Describe(request);
        await using var conn = await db.OpenConnectionAsync(ct);
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO marb_core.jobs(id,household_id,scope_kind,scope_id,type,payload,idempotency_key,request_hash,max_attempts)
            VALUES(@id,@household,@kind,@scope,@type,@payload,@key,@hash,@max)
            ON CONFLICT(household_id,scope_kind,scope_id,type,idempotency_key) DO NOTHING
            RETURNING *
            """,conn))
        {
            insert.AddScope(request.OwnerScope);
            insert.Parameters.AddWithValue("id",Guid.NewGuid());
            insert.Parameters.AddWithValue("type",request.Type);
            insert.Add("payload",NpgsqlDbType.Jsonb,payload);
            insert.Parameters.AddWithValue("key",request.IdempotencyKey);
            insert.Parameters.AddWithValue("hash",hash);
            insert.Parameters.AddWithValue("max",request.MaxAttempts);
            var rows = await insert.ReadAsync(Read,ct);
            if (rows.Count==1) return rows[0];
        }
        // Separate statement: READ COMMITTED sees the winner after unique-index contention.
        return await FindCoreAsync(conn,request,hash,ct)
            ??throw new MarbException(409,"idempotency_conflict","The original job could not be resolved.");
    }
    public async Task<Job?> FindAsync(JobRequest request,CancellationToken ct)
    {
        await RequireReadyAsync(ct);
        var (_,hash)=Describe(request);
        await using var conn=await db.OpenConnectionAsync(ct);
        return await FindCoreAsync(conn,request,hash,ct);
    }
    private static async Task<Job?> FindCoreAsync(NpgsqlConnection conn,JobRequest request,string hash,CancellationToken ct)
    {
        await using var existing = new NpgsqlCommand(
            "SELECT * FROM marb_core.jobs WHERE "+Sql.Scope+" AND type=@type AND idempotency_key=@key",conn);
        existing.AddScope(request.OwnerScope);
        existing.Parameters.AddWithValue("type",request.Type);
        existing.Parameters.AddWithValue("key",request.IdempotencyKey);
        await using var r = await existing.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        if(r.Text("request_hash")!=hash)
            throw new MarbException(409,"idempotency_conflict","The key was used for a different job request.");
        return Read(r);
    }
    public async Task<Job?> GetAsync(OwnerScope scope, Guid id, CancellationToken ct)
    {
        await RequireReadyAsync(ct);
        await using var cmd = db.CreateCommand("SELECT * FROM marb_core.jobs WHERE "+Sql.Scope+" AND id=@id");
        cmd.AddScope(scope); cmd.Parameters.AddWithValue("id",id);
        return (await cmd.ReadAsync(Read,ct)).SingleOrDefault();
    }
    public async Task<Page<Job>> ListAsync(OwnerScope scope,string? cursor,int limit,CancellationToken ct)
    {
        await RequireReadyAsync(ct);
        await using var cmd = db.CreateCommand("SELECT * FROM marb_core.jobs WHERE "+Sql.Scope+
            " AND (@cursor IS NULL OR id>@cursor) ORDER BY id LIMIT @limit");
        cmd.AddScope(scope); cmd.PageParams(cursor,limit);
        return Sql.Page(await cmd.ReadAsync(Read,ct),limit,j=>j.Id);
    }
    private const string CancelSql = """
            UPDATE marb_core.jobs SET
              state=CASE WHEN state='Queued' THEN 'Cancelled' ELSE state END,
              cancellation_requested=CASE WHEN state IN ('Queued','Running') THEN true ELSE cancellation_requested END,
              updated_at=CASE WHEN state IN ('Queued','Running') AND NOT cancellation_requested THEN clock_timestamp() ELSE updated_at END
            WHERE
            """+" "+Sql.Scope+" AND id=@id RETURNING *";
    private static async Task<Job?> CancelCommandAsync(NpgsqlCommand cmd,OwnerScope scope,Guid id,CancellationToken ct)
    {
        cmd.AddScope(scope);cmd.Parameters.AddWithValue("id",id);
        return (await cmd.ReadAsync(Read,ct)).SingleOrDefault();
    }
    public async Task<Job?> CancelAsync(OwnerScope scope,Guid id,CancellationToken ct)
    {
        await RequireReadyAsync(ct);
        await using var cmd=db.CreateCommand(CancelSql);
        return await CancelCommandAsync(cmd,scope,id,ct);
    }
    public async Task<Job> CancelIdempotentlyAsync(OwnerScope scope,Guid id,Guid actorId,string key,CancellationToken ct)
    {
        await RequireReadyAsync(ct);
        var fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id.ToString("D"))));
        return await new PostgresIdempotencyStore(db).ExecuteAtomicAsync(
            new IdempotencyRequest(scope,actorId,"jobs.cancel",key,fingerprint),async (conn,tx,token)=>
            {
                await using var cmd=new NpgsqlCommand(CancelSql,conn,tx);
                return await CancelCommandAsync(cmd,scope,id,token)
                    ??throw new MarbException(404,"not_found","Job not found.");
            },ct);
    }

    /// Expired leases are recovered in bounded batches. A crashed final attempt fails,
    /// while cancellation wins over retry. No in-memory state is authoritative.
    public async Task<int> RecoverExpiredAsync(CancellationToken ct)
    {
        if(!await ReadyAsync(ct)) return 0;
        await using var cmd = db.CreateCommand("""
            WITH expired AS (
              SELECT id FROM marb_core.jobs WHERE state='Running' AND lease_expires_at<=clock_timestamp()
              ORDER BY lease_expires_at,id FOR UPDATE SKIP LOCKED LIMIT 128
            )
            UPDATE marb_core.jobs j SET
              state=CASE WHEN cancellation_requested THEN 'Cancelled'
                         WHEN attempt>=max_attempts THEN 'Failed' ELSE 'Queued' END,
              safe_error_code=CASE WHEN cancellation_requested THEN NULL ELSE 'lease_expired' END,
              worker_id=NULL,lease_expires_at=NULL,progress=NULL,
              available_at=clock_timestamp(),updated_at=clock_timestamp()
            FROM expired WHERE j.id=expired.id
            """);
        return await cmd.ExecuteNonQueryAsync(ct);
    }
    public async Task<JobLease?> TryLeaseAsync(Guid workerId,IReadOnlyCollection<string> types,TimeSpan duration,CancellationToken ct)
    {
        if(!await ReadyAsync(ct)) return null;
        if (workerId==Guid.Empty || types.Count is < 1 or > 64)
            throw new MarbException(400,"invalid_worker","Invalid worker or supported job types.");
        foreach(var type in types) Sql.Token(type);
        Sql.LeaseDuration(duration);
        await RecoverExpiredAsync(ct);
        await using var cmd = db.CreateCommand("""
            WITH candidate AS (
              SELECT id FROM marb_core.jobs
              WHERE state='Queued' AND NOT cancellation_requested AND attempt<max_attempts
                AND available_at<=clock_timestamp() AND type=ANY(@types)
              ORDER BY available_at,id FOR UPDATE SKIP LOCKED LIMIT 1
            )
            UPDATE marb_core.jobs j SET state='Running',worker_id=@worker,
              attempt=attempt+1,fence=fence+1,lease_expires_at=clock_timestamp()+@duration,
              progress=NULL,safe_error_code=NULL,updated_at=clock_timestamp()
            FROM candidate WHERE j.id=candidate.id RETURNING j.*
            """);
        cmd.Parameters.AddWithValue("worker",workerId);
        cmd.Parameters.AddWithValue("types",types.ToArray());
        cmd.Parameters.AddWithValue("duration",duration);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        using var doc=JsonDocument.Parse(r.Text("payload"));
        return new(Read(r),workerId,r.Long("fence"),r.Time("lease_expires_at"),doc.RootElement.Clone());
    }
    private const string ActiveLease = Sql.Scope+" AND id=@id AND type=@type AND attempt=@attempt AND state='Running' AND worker_id=@worker AND fence=@fence AND lease_expires_at>clock_timestamp()";
    private static void BindLease(NpgsqlCommand cmd,JobLease lease)
    {
        if(lease.Job.Id==Guid.Empty || lease.WorkerId==Guid.Empty || lease.Fence<1 || lease.Job.Attempt<1)
            throw new MarbException(400,"invalid_lease","Invalid job lease.");
        Sql.Token(lease.Job.Type);
        cmd.AddScope(lease.Job.OwnerScope);
        cmd.Parameters.AddWithValue("id",lease.Job.Id);
        cmd.Parameters.AddWithValue("type",lease.Job.Type);
        cmd.Parameters.AddWithValue("attempt",lease.Job.Attempt);
        cmd.Parameters.AddWithValue("worker",lease.WorkerId);
        cmd.Parameters.AddWithValue("fence",lease.Fence);
    }

    /// Transaction participant for a trusted, already-validated output publisher.
    /// The caller owns the transaction, module journal and authorization/quota locks.
    /// Return the authoritative stored payload, not the caller's copy. Cancellation,
    /// re-lease and recovery serialize on this row. No network/filesystem work under lock.
    public static async Task<JobLease> LockActiveForPublicationAsync(NpgsqlConnection conn,
        NpgsqlTransaction tx,JobLease lease,CancellationToken ct)
    {
        PublicationTransaction.Require(conn,tx);
        await using var cmd=new NpgsqlCommand("SELECT * FROM marb_core.jobs WHERE "+
            ActiveLease+" AND NOT cancellation_requested FOR UPDATE",conn,tx);
        BindLease(cmd,lease);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct)) throw PublicationTransaction.LeaseLost();
        using var doc=JsonDocument.Parse(r.Text("payload"));
        return new(Read(r),r.Uuid("worker_id"),r.Long("fence"),r.Time("lease_expires_at"),doc.RootElement.Clone());
    }

    /// Final statement after all module journal, catalog and quota changes. All must
    /// share this transaction. If the lease expired or cancellation won, throw and
    /// ROLL BACK the entire transaction. Caller commits immediately on success.
    public static async Task<Job> CompletePublicationAsync(NpgsqlConnection conn,
        NpgsqlTransaction tx,JobLease lease,CancellationToken ct)
    {
        PublicationTransaction.Require(conn,tx);
        await using var cmd=new NpgsqlCommand("""
            UPDATE marb_core.jobs SET state='Succeeded',progress=1,safe_error_code=NULL,
              worker_id=NULL,lease_expires_at=NULL,updated_at=clock_timestamp() WHERE
            """+" "+ActiveLease+" AND NOT cancellation_requested RETURNING *",conn,tx);
        BindLease(cmd,lease);
        return (await cmd.ReadAsync(Read,ct)).SingleOrDefault()??throw PublicationTransaction.LeaseLost();
    }
    public async Task<bool> RenewAsync(JobLease lease,TimeSpan duration,double? progress,CancellationToken ct)
    {
        if(!await ReadyAsync(ct)) return false;
        Sql.LeaseDuration(duration);
        if (progress is double p && (!double.IsFinite(p) || p<0 || p>1))
            throw new MarbException(400,"invalid_progress","Progress must be in [0,1].");
        await using var cmd=db.CreateCommand("""
            UPDATE marb_core.jobs SET lease_expires_at=clock_timestamp()+@duration,
            progress=COALESCE(@progress,progress),updated_at=clock_timestamp() WHERE
            """+" "+ActiveLease+" AND NOT cancellation_requested");
        BindLease(cmd,lease);
        cmd.Parameters.AddWithValue("duration",duration);
        cmd.Add("progress",NpgsqlDbType.Double,progress);
        return await cmd.ExecuteNonQueryAsync(ct)==1;
    }
    public async Task<bool> CompleteAsync(JobLease lease,JobCompletion completion,CancellationToken ct)
    {
        if(!await ReadyAsync(ct)) return false;
        if (!Enum.IsDefined(completion.Outcome)) throw new MarbException(400,"invalid_outcome","Invalid lease outcome.");
        if(completion.SafeErrorCode is not null) Sql.Token(completion.SafeErrorCode);
        var delay=completion.RetryDelay??TimeSpan.FromSeconds(30);
        if(delay<TimeSpan.Zero || delay>TimeSpan.FromHours(24))
            throw new MarbException(400,"invalid_retry","Invalid retry delay.");
        await using var cmd=db.CreateCommand("""
            UPDATE marb_core.jobs SET
              state=CASE WHEN cancellation_requested OR @outcome='Cancelled' THEN 'Cancelled'
                  WHEN @outcome='Succeeded' THEN 'Succeeded'
                  WHEN @outcome='Retry' AND attempt<max_attempts THEN 'Queued' ELSE 'Failed' END,
              safe_error_code=CASE WHEN cancellation_requested OR @outcome IN ('Succeeded','Cancelled')
                  THEN NULL ELSE COALESCE(@error,'job_failed') END,
              progress=CASE WHEN @outcome='Succeeded' AND NOT cancellation_requested THEN 1 ELSE NULL END,
              available_at=clock_timestamp()+@delay,worker_id=NULL,lease_expires_at=NULL,updated_at=clock_timestamp()
            WHERE
            """+" "+ActiveLease+" AND (NOT cancellation_requested OR @outcome<>'Succeeded')");
        BindLease(cmd,lease);
        cmd.Parameters.AddWithValue("outcome",completion.Outcome.ToString());
        cmd.Add("error",NpgsqlDbType.Text,completion.SafeErrorCode);
        cmd.Parameters.AddWithValue("delay",delay);
        return await cmd.ExecuteNonQueryAsync(ct)==1;
    }
}
