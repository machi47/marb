using Marb.Contracts;
using Marb.Modules.Identity;
using Marb.Persistence;
using Microsoft.Extensions.Options;
using Npgsql;
using static Marb.Modules.Identity.IdentityDb;

namespace Marb.Modules.Quotas;

/// <summary>A noncreating observation, not a write authorization. ActualBytes
/// is populated only for a committed reservation.</summary>
public sealed record ReservationReceipt(Reservation Reservation,long? ActualBytes);
/// Single-volume conservative quota ledger. The ledger-wide PostgreSQL transaction
/// lock serializes capacity decisions across all scopes and across gateway processes.
/// No in-memory quota accounting or check-then-reserve race.
public sealed class QuotaLedger(IdentityDb db,IdentityService identity,IPhysicalSpaceProbe disk,
    IOptions<QuotaOptions> options,TimeProvider clock):IQuotaReservations
{
    private const string ScopeSql="household_id=@h AND scope_kind=@kind AND scope_id=@scope";
    private const string ReservationColumns="id,household_id,scope_kind,scope_id,reserved_bytes,class,expires_at,state,idempotency_key,lifetime_ticks,actual_bytes";
    private sealed record Account(long Limit,long Original,long Derivative,long Temporary,bool Verified,DateTimeOffset? ReconciledAt);
    private sealed record Row(Reservation Reservation,long LifetimeTicks,long? Actual);
    private sealed record Existing(Guid Id);
    private sealed record Deletion(string Class,long Bytes,DateTimeOffset ObservedAt);
    private sealed record Holds(long Bytes,long Count);
    private DateTimeOffset Now=>clock.GetUtcNow();
    private static MarbException Bad()=>new(400,"invalid_quota_request","Invalid quota request.");
    private static MarbException Missing()=>new(404,"reservation_not_found","Reservation is not available.");
    private static MarbException Conflict()=>new(409,"reservation_conflict","Reservation conflicts with current state.");
    private static MarbException Unavailable()=>new(503,"quota_unavailable","Quota enforcement is not configured or verified.");
    private static MarbException Full()=>new(429,"quota_exceeded","Storage quota or physical free-space floor would be exceeded.");
    public static DatabaseMigration Migration()
    {
        using var stream=typeof(QuotaLedger).Assembly.GetManifestResourceStream("Marb.Modules.Quotas.Migrations.001_quotas.sql")
            ??throw new InvalidOperationException("Missing quota migration.");
        using var reader=new StreamReader(stream);
        return new("quotas.001",reader.ReadToEnd());
    }

    public static DatabaseMigration ProviderCoverageMigration()
    {
        using var stream=typeof(QuotaLedger).Assembly.GetManifestResourceStream(
            "Marb.Modules.Quotas.Migrations.002_provider_coverage.sql")
            ??throw new InvalidOperationException("Missing provider coverage migration.");
        using var reader=new StreamReader(stream);
        return new("quotas.002-provider-coverage",reader.ReadToEnd(),
            ["quotas.001","identity.004-canonical-accounts"]);
    }

    private static void Validate(OwnerScope scope)
    {
        if(!scope.IsValid||scope.Kind is not (ScopeKind.PrivateUser or ScopeKind.HouseholdLibrary))throw Bad();
    }
    private static void Key(string? key)
    {
        if(key is null||key.Length is <1 or >128||key.Any(c=>!(char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.' or ':')))
            throw Bad();
    }
    private static (string,object)[] Args(OwnerScope s,params (string,object)[] extra)=>
        new (string,object)[]{("h",s.HouseholdId),("kind",s.Kind.ToString()),("scope",s.ScopeId)}.Concat(extra).ToArray();
    private static Task LockAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)=>
        ExecAsync(c,tx,"SELECT pg_advisory_xact_lock(742083190125)",ct);
    private async Task<T> LedgerAsync<T>(Func<NpgsqlConnection,NpgsqlTransaction,Task<T>> work,CancellationToken ct)
    {
        await using var c=await db.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await LockAsync(c,tx,ct);
        await ExpireWithinAsync(c,tx,ct);
        var result=await work(c,tx);
        await tx.CommitAsync(ct);
        return result;
    }
    private Task<int> ExpireWithinAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)=>
        ExecAsync(c,tx,"UPDATE marb_quotas.reservations SET state='Expired',updated_at=@now WHERE state='Pending' AND expires_at<=@now",
            ct,("now",Now));
    /// Expiry fences a stale writer, but holds capacity until explicit verified cleanup/recovery.
    public async Task<int> ExpireAsync(CancellationToken ct)
    {
        await using var c=await db.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await LockAsync(c,tx,ct);
        var count=await ExpireWithinAsync(c,tx,ct);
        await tx.CommitAsync(ct);
        return count;
    }

    private static Account ReadAccount(NpgsqlDataReader row)=>new(row.GetInt64(0),row.GetInt64(1),row.GetInt64(2),row.GetInt64(3),
        row.GetBoolean(4),row.IsDBNull(5)?null:Time(row,5));
    private static Row ReadReservation(NpgsqlDataReader row)=>new(new(row.GetGuid(0),new(row.GetGuid(1),
        Enum.Parse<ScopeKind>(row.GetString(2)),row.GetGuid(3)),row.GetInt64(4),Enum.Parse<StorageClass>(row.GetString(5)),
        Time(row,6),Enum.Parse<ReservationState>(row.GetString(7)),row.GetString(8)),row.GetInt64(9),row.IsDBNull(10)?null:row.GetInt64(10));
    private static Task<Account?> AccountAsync(NpgsqlConnection c,NpgsqlTransaction? tx,OwnerScope s,CancellationToken ct)=>
        OneAsync(c,tx,$"SELECT limit_bytes,original_bytes,derivative_bytes,temporary_bytes,coverage_verified,reconciled_at FROM marb_quotas.accounts WHERE {ScopeSql}",
            ReadAccount,ct,Args(s));
    private static Task<Row?> ByIdAsync(NpgsqlConnection c,NpgsqlTransaction tx,OwnerScope s,Guid id,CancellationToken ct)=>
        OneAsync(c,tx,$"SELECT {ReservationColumns} FROM marb_quotas.reservations WHERE {ScopeSql} AND id=@id",
            ReadReservation,ct,Args(s,("id",id)));
    private static async Task<Holds> HoldsAsync(NpgsqlConnection c,NpgsqlTransaction tx,OwnerScope s,CancellationToken ct)
    {
        await using var cmd=Command(c,tx,$"""
            SELECT COALESCE(sum(reserved_bytes),0)::numeric,count(*) FROM marb_quotas.reservations
            WHERE {ScopeSql} AND state IN ('Pending','Expired')
            """,Args(s));
        await using var row=await cmd.ExecuteReaderAsync(ct);
        await row.ReadAsync(ct);
        var bytes=row.GetDecimal(0);
        if(bytes>long.MaxValue)throw Full();
        return new((long)bytes,row.GetInt64(1));
    }
    private static async Task<decimal> GlobalHeldAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var cmd=Command(c,tx,"SELECT COALESCE(sum(reserved_bytes),0)::numeric FROM marb_quotas.reservations WHERE state IN ('Pending','Expired')");
        return (decimal)(await cmd.ExecuteScalarAsync(ct))!;
    }
    private long? Free()
    {
        var o=options.Value;
        if(!o.Enabled||o.MinimumFreeBytes<0||o.MaxOutstandingPerScope is <1 or >10000)return null;
        var available=disk.AvailableBytes();
        return available>=0?available:null;
    }
    private static decimal Used(Account account)=>(decimal)account.Original+account.Derivative+account.Temporary;
    private static string Column(StorageClass c)=>c switch
    {
        StorageClass.Original=>"original_bytes",
        StorageClass.Derivative=>"derivative_bytes",
        StorageClass.Temporary=>"temporary_bytes",
        _=>throw Bad()
    };

    private static void ValidateRequest(ReservationRequest request)
    {
        Validate(request.Scope);Key(request.IdempotencyKey);_ = Column(request.Class);
        if(request.Bytes<0||request.Lifetime<TimeSpan.FromSeconds(1)||request.Lifetime>TimeSpan.FromDays(7))throw Bad();
    }
    private static void RequireMatch(Row row,ReservationRequest request)
    {
        if(row.Reservation.Scope!=request.Scope||row.Reservation.IdempotencyKey!=request.IdempotencyKey||
           row.Reservation.Bytes!=request.Bytes||row.Reservation.Class!=request.Class||
           row.LifetimeTicks!=request.Lifetime.Ticks)throw Conflict();
    }
    private ReservationReceipt Observe(Row row)
    {
        // Read-only recovery does not allocate, renew, release, or even persist
        // expiry. Project elapsed pending leases as Expired in the receipt.
        var r=row.Reservation;
        if(r.State==ReservationState.Pending&&r.ExpiresAt<=Now)r=r with{State=ReservationState.Expired};
        return new(r,row.Actual);
    }
    private static Task<Row?> ByKeyAsync(NpgsqlConnection c,NpgsqlTransaction? tx,OwnerScope s,string key,CancellationToken ct)=>
        OneAsync(c,tx,$"SELECT {ReservationColumns} FROM marb_quotas.reservations WHERE {ScopeSql} AND idempotency_key=@key",
            ReadReservation,ct,Args(s,("key",key)));

    /// Internal recovery only: exact scope/key, no writes even when quota is disabled.
    /// Never interpret a null receipt as proof that an external writer is quiescent.
    public async Task<Reservation?> FindAsync(OwnerScope scope,string idempotencyKey,CancellationToken ct)
    {
        Validate(scope);Key(idempotencyKey);
        await using var c=await db.OpenAsync(ct);
        var row=await ByKeyAsync(c,null,scope,idempotencyKey,ct);
        return row is null?null:Observe(row).Reservation;
    }
    /// Compare the original immutable reservation request to the stored receipt.
    public async Task<ReservationReceipt?> FindAsync(ReservationRequest request,CancellationToken ct)
    {
        ValidateRequest(request);
        await using var c=await db.OpenAsync(ct);
        var row=await ByKeyAsync(c,null,request.Scope,request.IdempotencyKey,ct);
        if(row is null)return null;
        RequireMatch(row,request);
        return Observe(row);
    }
    public async Task<ReservationReceipt?> GetReceiptAsync(OwnerScope scope,Guid reservationId,CancellationToken ct)
    {
        Validate(scope);if(reservationId==Guid.Empty)throw Bad();
        await using var c=await db.OpenAsync(ct);
        var row=await OneAsync(c,null,$"SELECT {ReservationColumns} FROM marb_quotas.reservations WHERE {ScopeSql} AND id=@id",
            ReadReservation,ct,Args(scope,("id",reservationId)));
        return row is null?null:Observe(row);
    }

    public Task<Reservation> ReserveAsync(ReservationRequest request,CancellationToken ct)
    {
        ValidateRequest(request);
        return LedgerAsync(async(c,tx)=>
        {
            var s=request.Scope;
            var existing=await ByKeyAsync(c,tx,s,request.IdempotencyKey,ct);
            if(existing is not null)
            {
                RequireMatch(existing,request);
                if(existing.Reservation.State==ReservationState.Pending)
                {
                    var oldAccount=await AccountAsync(c,tx,s,ct);
                    var currentFree=Free();
                    if(oldAccount?.Verified!=true||currentFree is null)throw Unavailable();
                    if(currentFree.Value<options.Value.MinimumFreeBytes)throw Full();
                }
                return existing.Reservation;
            }
            var account=await AccountAsync(c,tx,s,ct);
            var free=Free();
            if(account is null||!account.Verified||free is null)throw Unavailable();
            var held=await HoldsAsync(c,tx,s,ct);
            if(held.Count>=options.Value.MaxOutstandingPerScope||
               Used(account)+held.Bytes+request.Bytes>account.Limit)throw Full();
            var global=await GlobalHeldAsync(c,tx,ct);
            if((decimal)free.Value-options.Value.MinimumFreeBytes-global<request.Bytes)throw Full();
            var id=Guid.NewGuid();var now=Now;var expires=now.Add(request.Lifetime);
            await ExecAsync(c,tx,"""
                INSERT INTO marb_quotas.reservations(id,household_id,scope_kind,scope_id,reserved_bytes,class,state,idempotency_key,lifetime_ticks,expires_at,updated_at)
                VALUES(@id,@h,@kind,@scope,@bytes,@class,'Pending',@key,@ticks,@expires,@now)
                """,ct,Args(s,("id",id),("bytes",request.Bytes),("class",request.Class.ToString()),("key",request.IdempotencyKey),
                ("ticks",request.Lifetime.Ticks),("expires",expires),("now",now)));
            return new Reservation(id,s,request.Bytes,request.Class,expires,ReservationState.Pending,request.IdempotencyKey);
        },ct);
    }

    public Task<Reservation> CommitAsync(OwnerScope scope,Guid reservationId,long actualBytes,CancellationToken ct)=>
        CommitInternalAsync(scope,reservationId,actualBytes,false,ct);
    /// Trusted provider reconciliation only, after verifying the actual immutable provider output
    /// and ensuring stale workers cannot write again. Never expose this as a client route.
    public Task<Reservation> RecoverCommittedAsync(OwnerScope scope,Guid reservationId,long actualBytes,CancellationToken ct)=>
        CommitInternalAsync(scope,reservationId,actualBytes,true,ct);
    private Task<Reservation> CommitInternalAsync(OwnerScope s,Guid id,long actual,bool recover,CancellationToken ct)
    {
        Validate(s);if(id==Guid.Empty||actual<0)throw Bad();
        return LedgerAsync(async(c,tx)=>
        {
            var row=await ByIdAsync(c,tx,s,id,ct)??throw Missing();
            var r=row.Reservation;
            if(r.State==ReservationState.Committed)
            {
                if(row.Actual!=actual)throw Conflict();
                return r;
            }
            if(actual>r.Bytes||r.State!=ReservationState.Pending&&!(recover&&r.State==ReservationState.Expired))throw Conflict();
            return await ConvertWithinAsync(c,tx,r,actual,ct);
        },ct);
    }

    private async Task<Reservation> ConvertWithinAsync(NpgsqlConnection c,NpgsqlTransaction tx,Reservation r,long actual,CancellationToken ct)
    {
        // The existing ledger-wide lock protects both totals and reservations.
        var column=Column(r.Class);
        var account=await ExecAsync(c,tx,$"UPDATE marb_quotas.accounts SET {column}={column}+@actual WHERE {ScopeSql}",
            ct,Args(r.Scope,("actual",actual)));
        if(account!=1)throw Conflict();
        var changed=await ExecAsync(c,tx,$"""
            UPDATE marb_quotas.reservations SET state='Committed',actual_bytes=@actual,updated_at=@now
            WHERE {ScopeSql} AND id=@id AND state IN ('Pending','Expired')
            """,ct,Args(r.Scope,("actual",actual),("now",Now),("id",r.Id)));
        if(changed!=1)throw Conflict();
        return r with{State=ReservationState.Committed};
    }

    /// Strict conversion for a NEW atomically published output. The caller has
    /// already locked its journal/job, reauthorized the actor, verified the
    /// source and sealed the external output. All subsequent writes and terminal
    /// job success must use this same transaction. Roll back on any exception.
    /// Existing committed receipts deliberately conflict: only the caller's
    /// immutable publication journal can prove a complete replay, not a charge.
    public async Task<Reservation> CommitForPublicationAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        Reservation expected,long actualBytes,CancellationToken ct)
    {
        RequirePublicationTransaction(c,tx);
        Validate(expected.Scope);Key(expected.IdempotencyKey);_=Column(expected.Class);
        if(expected.Id==Guid.Empty||expected.State!=ReservationState.Pending||
           expected.Bytes<0||actualBytes<0||actualBytes>expected.Bytes)throw Conflict();
        await LockAsync(c,tx,ct);
        // Do not scan/update unrelated expired rows in the publication transaction.
        // The receipt's actual persisted expiry is the fence; state may lag expiry.
        var row=await ByIdAsync(c,tx,expected.Scope,expected.Id,ct)??throw Missing();
        var actual=row.Reservation;
        if(actual.State!=ReservationState.Pending||actual.ExpiresAt<=Now||
           actual.Bytes!=expected.Bytes||actual.Class!=expected.Class||
           actual.IdempotencyKey!=expected.IdempotencyKey)throw Conflict();
        var account=await AccountAsync(c,tx,expected.Scope,ct);
        if(!options.Value.Enabled||account?.Verified!=true)throw Unavailable();
        // No external disk/provider I/O under shared DB locks. Actual bytes were
        // pre-reserved and sealed; physical probe was required before writes.
        // A later floor breach/limit reduction cannot erase consumed bytes.
        return await ConvertWithinAsync(c,tx,actual,actualBytes,ct);
    }

    /// Trusted caller must confirm staged/provider output does not remain before releasing.
    /// Expired holds are not reclaimed automatically, avoiding phantom physical space.
    public Task<Reservation> ReleaseAsync(OwnerScope s,Guid id,CancellationToken ct)
    {
        Validate(s);if(id==Guid.Empty)throw Bad();
        return LedgerAsync(async(c,tx)=>
        {
            var row=await ByIdAsync(c,tx,s,id,ct)??throw Missing();
            var r=row.Reservation;
            if(r.State==ReservationState.Committed)throw Conflict();
            if(r.State==ReservationState.Released)return r;
            await ExecAsync(c,tx,"UPDATE marb_quotas.reservations SET state='Released',updated_at=@now WHERE id=@id",ct,("now",Now),("id",id));
            return r with{State=ReservationState.Released};
        },ct);
    }

    public Task<StorageUsage> GetUsageAsync(OwnerScope s,CancellationToken ct)
    {
        Validate(s);
        return LedgerAsync(async(c,tx)=>
        {
            var account=await AccountAsync(c,tx,s,ct);
            var held=await HoldsAsync(c,tx,s,ct);var free=Free();
            return new StorageUsage(s,account?.Limit,account?.Original??0,account?.Derivative??0,account?.Temporary??0,
                held.Bytes,free,account?.Verified==true&&free is not null);
        },ct);
    }

    /// Administrator can allocate limits but cannot attest provider accounting or reset used bytes.
    public Task SetLimitAsync(Principal admin,OwnerScope s,long limit,CancellationToken ct)
    {
        Validate(s);if(limit<0||s.HouseholdId!=admin.HouseholdId)throw Bad();
        return db.WriteAsync(async(c,tx)=>
        {
            await identity.RequireCurrentAsync(c,tx,admin,true,ct);
            await LockAsync(c,tx,ct);
            if(s.Kind==ScopeKind.PrivateUser&&await OneAsync(c,tx,
                "SELECT id FROM marb_identity.users WHERE id=@scope AND household_id=@h",r=>new Existing(r.GetGuid(0)),ct,Args(s)) is null)
                throw IdentityRules.Forbidden();
            await ExecAsync(c,tx,"""
                INSERT INTO marb_quotas.accounts(household_id,scope_kind,scope_id,limit_bytes)
                VALUES(@h,@kind,@scope,@limit)
                ON CONFLICT(household_id,scope_kind,scope_id) DO UPDATE SET limit_bytes=EXCLUDED.limit_bytes
                """,ct,Args(s,("limit",limit)));
            await AuditAsync(c,tx,Now,s.HouseholdId,admin.UserId,s.ScopeId,"quota.limit.set",ct);
            return true;
        },ct);
    }

    /// Trusted adapter/host-only baseline and reconciliation. Caller must quiesce all
    /// writers before observing provider usage. Partial coverage disables new reserves.
    /// A verified snapshot replaces totals only with no outstanding holds and a newer
    /// observation time; it never erases unverified pending output.
    public Task ReconcileAsync(OwnerScope s,ProviderUsageSnapshot snapshot,CancellationToken ct)
    {
        Validate(s);
        if(snapshot.OriginalBytes<0||snapshot.DerivativeBytes<0||snapshot.TemporaryBytes<0||
            snapshot.ObservedAt.Offset!=TimeSpan.Zero||snapshot.ObservedAt>Now)throw Bad();
        return LedgerAsync(async(c,tx)=>
        {
            var account=await AccountAsync(c,tx,s,ct)??throw Unavailable();
            if(account.ReconciledAt is DateTimeOffset previous&&snapshot.ObservedAt<=previous)throw Conflict();
            if(!snapshot.CoverageComplete)
            {
                await ExecAsync(c,tx,$"UPDATE marb_quotas.accounts SET coverage_verified=false,reconciled_at=@observed WHERE {ScopeSql}",ct,Args(s,("observed",snapshot.ObservedAt)));
                await AuditAsync(c,tx,Now,s.HouseholdId,Guid.Empty,s.ScopeId,"quota.coverage.unverified",ct);
                return true;
            }
            var held=await HoldsAsync(c,tx,s,ct);
            if(held.Count>0)throw Conflict();
            // Refuse snapshots older than any ledger mutation which could otherwise
            // erase a concurrently committed upload or previously verified deletion.
            await using(var check=Command(c,tx,$"""
                SELECT EXISTS(SELECT 1 FROM marb_quotas.reservations WHERE {ScopeSql} AND updated_at>@observed)
                    OR EXISTS(SELECT 1 FROM marb_quotas.deletions WHERE {ScopeSql} AND observed_at>@observed)
                """,Args(s,("observed",snapshot.ObservedAt))))
                if((bool)(await check.ExecuteScalarAsync(ct))!)throw Conflict();
            await ExecAsync(c,tx,$"""
                UPDATE marb_quotas.accounts SET original_bytes=@original,derivative_bytes=@derivative,temporary_bytes=@temporary,
                    coverage_verified=true,reconciled_at=@observed WHERE {ScopeSql}
                """,ct,Args(s,("original",snapshot.OriginalBytes),("derivative",snapshot.DerivativeBytes),
                ("temporary",snapshot.TemporaryBytes),("observed",snapshot.ObservedAt)));
            await AuditAsync(c,tx,Now,s.HouseholdId,Guid.Empty,s.ScopeId,"quota.reconcile",ct);
            return true;
        },ct);
    }

    /// Trusted provider verifies permanent deletion, then accounts it once.
    /// Trash/version retention still consumes space until actual removal.
    public Task RecordDeletionAsync(OwnerScope s,StorageClass storageClass,long bytes,string idempotencyKey,DateTimeOffset providerObservedAt,CancellationToken ct)
    {
        Validate(s);Key(idempotencyKey);var column=Column(storageClass);
        if(bytes<=0||providerObservedAt.Offset!=TimeSpan.Zero||providerObservedAt>Now)throw Bad();
        // PostgreSQL timestamptz has microsecond precision.
        providerObservedAt=new DateTimeOffset(providerObservedAt.Ticks-providerObservedAt.Ticks%10,TimeSpan.Zero);
        return LedgerAsync(async(c,tx)=>
        {
            var account=await AccountAsync(c,tx,s,ct)??throw Unavailable();
            var existing=await OneAsync(c,tx,$"""
                SELECT class,bytes,observed_at FROM marb_quotas.deletions WHERE {ScopeSql} AND idempotency_key=@key
                """,r=>new Deletion(r.GetString(0),r.GetInt64(1),Time(r,2)),ct,Args(s,("key",idempotencyKey)));
            if(existing is not null)
            {
                if(existing.Class!=storageClass.ToString()||existing.Bytes!=bytes||existing.ObservedAt!=providerObservedAt)throw Conflict();
                return true;
            }
            if(account.ReconciledAt is DateTimeOffset previous&&providerObservedAt<=previous)throw Conflict();
            var used=storageClass switch{StorageClass.Original=>account.Original,StorageClass.Derivative=>account.Derivative,_=>account.Temporary};
            if(bytes>used)throw Conflict();
            await ExecAsync(c,tx,$"UPDATE marb_quotas.accounts SET {column}={column}-@bytes WHERE {ScopeSql}",ct,Args(s,("bytes",bytes)));
            await ExecAsync(c,tx,"""
                INSERT INTO marb_quotas.deletions(household_id,scope_kind,scope_id,idempotency_key,class,bytes,observed_at)
                VALUES(@h,@kind,@scope,@key,@class,@bytes,@now)
                """,ct,Args(s,("key",idempotencyKey),("class",storageClass.ToString()),("bytes",bytes),("now",providerObservedAt)));
            return true;
        },ct);
    }

    /// Trusted upload adapter checks the lease before external writes. This cannot
    /// fence a provider operation already in flight; provider-side fencing is still required.
    public Task<Reservation> EnsurePendingAsync(OwnerScope s,Guid id,CancellationToken ct)
    {
        Validate(s);if(id==Guid.Empty)throw Bad();
        return LedgerAsync(async(c,tx)=>
        {
            var row=await ByIdAsync(c,tx,s,id,ct)??throw Missing();
            if(row.Reservation.State!=ReservationState.Pending)throw Conflict();
            var account=await AccountAsync(c,tx,s,ct);var free=Free();
            if(account?.Verified!=true||free is null)throw Unavailable();
            if(free.Value<options.Value.MinimumFreeBytes)throw Full();
            return row.Reservation;
        },ct);
    }
    public async Task<IReadOnlyList<Reservation>> ListExpiredAsync(OwnerScope s,int limit,CancellationToken ct)
    {
        Validate(s);if(limit is <1 or >100)throw Bad();
        return await LedgerAsync(async(c,tx)=>
        {
            var rows=await ManyAsync(c,tx,$"SELECT {ReservationColumns} FROM marb_quotas.reservations WHERE {ScopeSql} AND state='Expired' ORDER BY expires_at,id LIMIT @limit",
                ReadReservation,ct,Args(s,("limit",limit)));
            return (IReadOnlyList<Reservation>)rows.Select(row=>row.Reservation).ToArray();
        },ct);
    }
}
