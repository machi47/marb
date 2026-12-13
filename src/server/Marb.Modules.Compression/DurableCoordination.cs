using System.Security.Cryptography;
using System.Text.Json;
using Marb.Contracts;
using Marb.Persistence;
using Marb.Workers.Media;
using Npgsql;
using NpgsqlTypes;

namespace Marb.Modules.Compression;

public sealed record CompressionPublicationContext(JobLease Lease, CompressionJobPayload Payload,
    AttemptBudget Budget, string ProviderReference, ArtifactReceipt Receipt, long AccountedBytes);

/// REQUIRED cross-owner adapter (#10). In ONE database transaction, lock the module
/// admission/attempt via RecordAsync's ordering, verify the shared active lease/fence,
/// cancellation, current actor/grants and immutable source version/hash, commit the real
/// derivative quota (AccountedBytes), register the immutable catalog reference + outbox,
/// call CompressionPublicationJournal.RecordAsync, and transition the shared job to
/// Succeeded. All-or-nothing, idempotent scoped replay. Cancellation cannot win after
/// publication. Do not perform these as independent public service calls. The adapter
/// is not installed by this lane until core/identity approve the common transaction API.
public interface ICompressionPublicationTransaction
{
    Task<CompressionResult> PublishAsync(CompressionPublicationContext context, CancellationToken ct);
}

/// Host proof must fence a stale attempt and prove every writer/child has stopped, not
/// merely observe an expired database lease. A negative or unknown proof preserves bytes
/// and holds. The same attempt can never reopen after a positive proof.
public interface ICompressionWorkspaceFence
{
    Task<bool> FenceAndConfirmQuiescentAsync(AttemptIntent intent, CancellationToken ct);
}

public interface ICompressionMaintenance
{
    Task ReconcileAdmissionsAsync(CompressionArtifactStore store, int limit, CancellationToken ct);
}

internal sealed record AdmissionRow(Guid Id, OwnerScope Scope, Guid ActorId, string Key, string Fingerprint,
    CompressionJobPayload Payload, long TemporaryBytes, long DerivativeBytes,
    Guid? TemporaryId, Guid? DerivativeId, string Phase, Guid? JobId, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
internal sealed record AttemptRow(Guid Id, Guid AdmissionId, Guid JobId, int Number, Guid WorkerId, long Fence, string State, string WriterProtocol);
internal sealed record PublicationRow(Guid AttemptId, string Reference, long AccountedBytes, CompressionResult Result);

/// Owns only marb_compression schema. Shared job/catalog/quota writes use their APIs or
/// the explicitly coordinated atomic-publication adapter. No hidden schema coupling.
public sealed class CompressionPublicationJournal(NpgsqlDataSource db)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const string AdmissionColumns = "id,household_id,scope_kind,scope_id,actor_id,request_key,fingerprint,payload::text,temporary_bytes,derivative_bytes,temporary_id,derivative_id,phase,job_id,created_at,updated_at";
    private const string AttemptColumns = "id,admission_id,job_id,attempt_number,worker_id,fence,state,writer_protocol";
    public static DatabaseMigration Migration()
    {
        using var stream = typeof(CompressionPublicationJournal).Assembly.GetManifestResourceStream(
            "Marb.Modules.Compression.Migrations.001_compression.sql") ??
            throw new InvalidOperationException("Compression migration missing.");
        using var reader = new StreamReader(stream);
        return new("compression.001", reader.ReadToEnd(), ["core.001"]);
    }

    public static DatabaseMigration ManagedWriterMigration()
    {
        using var stream = typeof(CompressionPublicationJournal).Assembly.GetManifestResourceStream(
            "Marb.Modules.Compression.Migrations.002_managed_writer.sql") ??
            throw new InvalidOperationException("Compression writer migration missing.");
        using var reader = new StreamReader(stream);
        return new("compression.002-managed-writer", reader.ReadToEnd(), ["compression.001"]);
    }

    internal static NpgsqlCommand Command(NpgsqlConnection c, NpgsqlTransaction? tx, string sql,
        params (string Name, object Value)[] args)
    {
        var cmd = new NpgsqlCommand(sql, c, tx) { CommandTimeout = 20 };
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }
    internal static async Task<int> ExecuteAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string sql,
        CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var cmd = Command(c, tx, sql, args);
        return await cmd.ExecuteNonQueryAsync(ct);
    }
    private static async Task<T?> OneAsync<T>(NpgsqlConnection c, NpgsqlTransaction? tx, string sql,
        Func<NpgsqlDataReader,T> read, CancellationToken ct, params (string Name, object Value)[] args) where T:class
    {
        await using var cmd = Command(c, tx, sql, args);
        await using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        T result = read(row);
        if (await row.ReadAsync(ct)) throw Fault();
        return result;
    }
    private static T Parse<T>(string json) where T:class =>
        JsonSerializer.Deserialize<T>(json, Json) ?? throw Fault();
    private static Guid? NullableId(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetGuid(i);
    private static AdmissionRow ReadAdmission(NpgsqlDataReader r) => new(r.GetGuid(0),
        new(r.GetGuid(1), Enum.Parse<ScopeKind>(r.GetString(2)), r.GetGuid(3)), r.GetGuid(4), r.GetString(5),
        r.GetString(6), Parse<CompressionJobPayload>(r.GetString(7)), r.GetInt64(8), r.GetInt64(9),
        NullableId(r,10), NullableId(r,11), r.GetString(12), NullableId(r,13),
        r.GetFieldValue<DateTimeOffset>(14),r.GetFieldValue<DateTimeOffset>(15));
    private static AttemptRow ReadAttempt(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2),
        r.GetInt32(3), r.GetGuid(4), r.GetInt64(5), r.GetString(6), r.GetString(7));
    private static PublicationRow ReadPublication(NpgsqlDataReader r) =>
        new(r.GetGuid(0),r.GetString(1),r.GetInt64(2),Parse<CompressionResult>(r.GetString(3)));

    internal static MarbException Fault() =>
        new(503, "compression_reconciliation_required", "Compression intent requires reconciliation.");
    internal static MarbException Conflict() =>
        new(409, "idempotency_conflict", "Compression request conflicts with an existing intent.");

    internal async Task<AdmissionRow> EnsureAsync(Principal actor, OwnerScope scope, CompressionJobPayload payload,
        string key, long temporary, long derivative, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        // A refreshed/re-enrolled session may replay the same intent, but does not
        // silently replace the original actor/session in the persisted worker payload.
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { payload.AssetId, payload.AssetVersion, payload.SourceBytes,
                SourceSha256 = payload.SourceSha256.ToLowerInvariant(), payload.Policy }, Json)));
        var durable = payload with { AdmissionId = id, SourceSha256 = payload.SourceSha256.ToLowerInvariant() };
        await using var c = await db.OpenConnectionAsync(ct);
        await ExecuteAsync(c,null,"""
            INSERT INTO marb_compression.admissions(id,household_id,scope_kind,scope_id,actor_id,request_key,
              fingerprint,payload,temporary_bytes,derivative_bytes)
            VALUES(@id,@h,@kind,@scope,@actor,@key,@fingerprint,CAST(@payload AS jsonb),@temporary,@derivative)
            ON CONFLICT(household_id,scope_kind,scope_id,actor_id,request_key) DO NOTHING
            """,ct,("id",id),("h",scope.HouseholdId),("kind",scope.Kind.ToString()),("scope",scope.ScopeId),
            ("actor",actor.UserId),("key",key),("fingerprint",fingerprint),
            ("payload",JsonSerializer.Serialize(durable,Json)),("temporary",temporary),("derivative",derivative));
        var row = await OneAsync(c,null,"SELECT "+AdmissionColumns+"""
             FROM marb_compression.admissions
             WHERE household_id=@h AND scope_kind=@kind AND scope_id=@scope AND actor_id=@actor AND request_key=@key
            """,ReadAdmission,ct,("h",scope.HouseholdId),("kind",scope.Kind.ToString()),("scope",scope.ScopeId),
            ("actor",actor.UserId),("key",key)) ?? throw Fault();
        if (!BoundedIo.SameHash(row.Fingerprint,fingerprint) || row.TemporaryBytes!=temporary ||
            row.DerivativeBytes!=derivative || row.Payload.AdmissionId!=row.Id)
            throw Conflict();
        return row;
    }

    internal static Task<AdmissionRow?> LockAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid id,CancellationToken ct) =>
        OneAsync(c,tx,"SELECT "+AdmissionColumns+" FROM marb_compression.admissions WHERE id=@id FOR UPDATE",
            ReadAdmission,ct,("id",id));

    internal async Task<T> WithLockAsync<T>(Guid id,
        Func<NpgsqlConnection,NpgsqlTransaction,AdmissionRow,Task<T>> action,CancellationToken ct)
    {
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        var row=await LockAsync(c,tx,id,ct)??throw Fault();
        var value=await action(c,tx,row);
        await tx.CommitAsync(ct);
        return value;
    }

    internal static Task<AttemptRow?> AttemptAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid id,CancellationToken ct) =>
        OneAsync(c,tx,"SELECT "+AttemptColumns+" FROM marb_compression.attempts WHERE id=@id FOR UPDATE",
            ReadAttempt,ct,("id",id));
    internal static Task<AttemptRow?> OpenAttemptAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid admission,CancellationToken ct) =>
        OneAsync(c,tx,"SELECT "+AttemptColumns+"""
             FROM marb_compression.attempts WHERE admission_id=@admission
             AND state IN ('Active','Abandoned','Committed') FOR UPDATE
            """,ReadAttempt,ct,("admission",admission));
    internal static Task<PublicationRow?> PublicationAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid admission,CancellationToken ct) =>
        OneAsync(c,tx,"SELECT attempt_id,provider_reference,accounted_bytes,result::text FROM marb_compression.publications WHERE admission_id=@id",
            ReadPublication,ct,("id",admission));

    internal async Task<Guid?> FindAdmissionAsync(Guid attemptId,CancellationToken ct)
    {
        await using var c=await db.OpenConnectionAsync(ct);
        await using var cmd=Command(c,null,"SELECT admission_id FROM marb_compression.attempts WHERE id=@id",("id",attemptId));
        return await cmd.ExecuteScalarAsync(ct) is Guid id?id:null;
    }

    internal async Task<IReadOnlyList<Guid>> PendingAdmissionsAsync(int limit,CancellationToken ct)
    {
        if(limit is <1 or >128)throw new ArgumentOutOfRangeException(nameof(limit));
        await using var c=await db.OpenConnectionAsync(ct);
        await using var cmd=Command(c,null,"""
            SELECT id FROM marb_compression.admissions
            WHERE phase<>'Closed' AND updated_at<=clock_timestamp()-interval '15 seconds'
            ORDER BY updated_at,id LIMIT @limit
            """,("limit",limit));
        await using var r=await cmd.ExecuteReaderAsync(ct);
        var ids=new List<Guid>();
        while(await r.ReadAsync(ct))ids.Add(r.GetGuid(0));
        return ids;
    }

    public async Task<CompressionResult?> GetCommittedAsync(OwnerScope scope,Guid jobId,CancellationToken ct)
    {
        if(!scope.IsValid||jobId==Guid.Empty)throw Fault();
        await using var c=await db.OpenConnectionAsync(ct);
        var row=await OneAsync(c,null,"""
            SELECT p.attempt_id,p.provider_reference,p.accounted_bytes,p.result::text
            FROM marb_compression.publications p JOIN marb_compression.admissions a ON a.id=p.admission_id
            WHERE p.job_id=@job AND a.job_id=@job AND a.household_id=@h AND a.scope_kind=@kind AND a.scope_id=@scope
            """,ReadPublication,ct,("job",jobId),("h",scope.HouseholdId),("kind",scope.Kind.ToString()),("scope",scope.ScopeId));
        return row?.Result;
    }

    /// Called by the coordinated publisher on its actual transaction/connection.
    /// Lock order: admission then attempt, before peer resource/quota/job locks.
    /// Use LockForPublicationAsync before peer side effects, then RecordAsync.
    public static async Task LockForPublicationAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        CompressionPublicationContext context,CancellationToken ct)
    {
        var row=await LockAsync(c,tx,context.Payload.AdmissionId,ct)??throw Fault();
        var attempt=await AttemptAsync(c,tx,context.Budget.AttemptId,ct)??throw Fault();
        ValidateContext(row,attempt,context);
        if(attempt.State is not ("Active" or "Committed" or "CommittedCleaned"))throw Fault();
    }

    /// Exact transaction-local replay of a prior publication. Call after locking
    /// the intent; a different receipt/reference/attempt is never replayed.
    internal static async Task<CompressionResult?> ReplayWithinAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        CompressionPublicationContext context,CancellationToken ct)
    {
        var row=await LockAsync(c,tx,context.Payload.AdmissionId,ct)??throw Fault();
        var attempt=await AttemptAsync(c,tx,context.Budget.AttemptId,ct)??throw Fault();
        ValidateContext(row,attempt,context);
        var existing=await PublicationAsync(c,tx,row.Id,ct);
        if(existing is null)
        {
            if(attempt.State!="Active"||row.Phase!="Queued")throw Fault();
            return null;
        }
        if(existing.AttemptId!=attempt.Id||existing.Reference!=context.ProviderReference||
            existing.AccountedBytes!=context.AccountedBytes||existing.Result.Receipt!=context.Receipt||
            existing.Result.JobId!=context.Lease.Job.Id||existing.Result.OriginalAssetId!=context.Payload.AssetId||
            existing.Result.DerivativeAssetId==Guid.Empty||!existing.Result.OriginalRetained||
            attempt.State is not ("Committed" or "CommittedCleaned"))throw Fault();
        return existing.Result;
    }

    public static async Task<CompressionResult> RecordAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        CompressionPublicationContext context,Guid derivativeAssetId,CancellationToken ct)
    {
        var row=await LockAsync(c,tx,context.Payload.AdmissionId,ct)??throw Fault();
        var attempt=await AttemptAsync(c,tx,context.Budget.AttemptId,ct)??throw Fault();
        ValidateContext(row,attempt,context);
        if(derivativeAssetId==Guid.Empty||derivativeAssetId==context.Payload.AssetId)throw Fault();
        var result=new CompressionResult(context.Lease.Job.Id,context.Payload.AssetId,derivativeAssetId,context.Receipt,true);
        var existing=await PublicationAsync(c,tx,row.Id,ct);
        if(existing is not null)
        {
            if(existing.AttemptId!=attempt.Id||existing.Reference!=context.ProviderReference||
                existing.AccountedBytes!=context.AccountedBytes||existing.Result!=result||
                attempt.State is not ("Committed" or "CommittedCleaned"))throw Fault();
            return existing.Result;
        }
        if(attempt.State!="Active"||row.Phase!="Queued")throw Fault();
        await ExecuteAsync(c,tx,"""
            INSERT INTO marb_compression.publications(admission_id,attempt_id,job_id,provider_reference,derivative_id,accounted_bytes,result)
            VALUES(@admission,@attempt,@job,@reference,@derivative,@bytes,CAST(@result AS jsonb))
            """,ct,("admission",row.Id),("attempt",attempt.Id),("job",attempt.JobId),("reference",context.ProviderReference),
            ("derivative",derivativeAssetId),("bytes",context.AccountedBytes),("result",JsonSerializer.Serialize(result,Json)));
        await ExecuteAsync(c,tx,"UPDATE marb_compression.attempts SET state='Committed',updated_at=clock_timestamp() WHERE id=@id",ct,("id",attempt.Id));
        return result;
    }

    private static void ValidateContext(AdmissionRow row,AttemptRow attempt,CompressionPublicationContext context)
    {
        var lease=context.Lease;var payload=context.Payload;var budget=context.Budget;var receipt=context.Receipt;
        if(row.Id!=payload.AdmissionId||row.Scope!=lease.Job.OwnerScope||row.Payload!=payload||
            row.JobId!=lease.Job.Id||row.Phase is not ("Queued" or "Closed")||attempt.AdmissionId!=row.Id||
            attempt.JobId!=lease.Job.Id||attempt.WorkerId!=lease.WorkerId||attempt.Fence!=lease.Fence||
            attempt.Number!=lease.Job.Attempt||attempt.Id!=budget.AttemptId||
            row.TemporaryId!=budget.Temporary.Id||row.DerivativeId!=budget.Derivative.Id||
            budget.Temporary.Scope!=row.Scope||budget.Derivative.Scope!=row.Scope||
            budget.Temporary.Class!=StorageClass.Temporary||budget.Derivative.Class!=StorageClass.Derivative||
            budget.Temporary.Bytes!=row.TemporaryBytes||budget.Derivative.Bytes!=row.DerivativeBytes||
            budget.Temporary.IdempotencyKey!="compression:"+row.Id.ToString("N")+":temp"||
            budget.Derivative.IdempotencyKey!="compression:"+row.Id.ToString("N")+":derived"||
            receipt.Mode!=payload.Policy.Mode||receipt.Mode==CompressionMode.PreserveOriginal||
            receipt.InputBytes!=payload.SourceBytes||!BoundedIo.SameHash(receipt.InputSha256,payload.SourceSha256)||
            receipt.OutputBytes<=0||receipt.OutputBytes>payload.Policy.MaxOutputBytes||!BoundedIo.IsSha256(receipt.OutputSha256)||
            context.AccountedBytes<receipt.OutputBytes||context.AccountedBytes>row.DerivativeBytes||
            context.AccountedBytes>budget.Derivative.Bytes||context.AccountedBytes-receipt.OutputBytes>CompressionArtifactStore.MetadataBudget||
            !context.ProviderReference.StartsWith("compression:v1:",StringComparison.Ordinal)||
            !Guid.TryParseExact(context.ProviderReference["compression:v1:".Length..],"N",out var objectId)||objectId!=attempt.Id||
            (receipt.Mode==CompressionMode.ReversibleArchive&&(!receipt.ExactByteRestorationVerified||receipt.OutputBytes>=receipt.InputBytes))||
            (receipt.Mode==CompressionMode.PixelLossless&&!receipt.ExactPixelsVerified))
            throw Fault();
    }
}

/// Real durable admission and attempt lifecycle using the shared quota/job/catalog/auth
/// services. No duplicate quota ledger and no direct writes to another lane's tables.
/// Activation additionally requires a coordinated atomic publisher and host quiescence proof.
/// Optional owner-supplied noncreating exact quota lookup. No new capacity may
/// be allocated merely to recover an ambiguous old reservation.
public interface ICompressionReservationLookup
{
    Task<Reservation?> FindAsync(ReservationRequest request,CancellationToken ct);
}

public sealed class DurableCompressionCoordinator(CompressionPublicationJournal journal,
    IJobQueue queue,IQuotaReservations quota,IAssetCatalog catalog,IResourceAuthorizer authorizer,
    ICompressionPublicationTransaction publisher,ICompressionWorkspaceFence workspaceFence,
    ProcessingLimits limits, TimeProvider clock, IJobRequestLookup? requestLookup = null, ICompressionReservationLookup? reservationLookup = null) : ICompressionCoordinator,ICompressionMaintenance
{
    private static readonly TimeSpan ReservationLifetime=TimeSpan.FromDays(1);
    private static readonly TimeSpan ReconcileAge=TimeSpan.FromHours(24);
    private static string ReservationKey(Guid admission,StorageClass kind)=>
        "compression:"+admission.ToString("N")+":"+(kind==StorageClass.Temporary?"temp":"derived");
    private static string JobKey(Guid admission)=>"compression."+admission.ToString("N");
    private IJobRequestLookup? Lookup => requestLookup ?? queue as IJobRequestLookup;
    private static JobRequest RequestFor(AdmissionRow a)=>new(CompressionOperations.JobType,a.Scope,
        JsonSerializer.SerializeToElement(a.Payload,CompressionPublicationJournal.Json),JobKey(a.Id),MaxAttempts:3);

    private async Task ReauthorizeAsync(Principal actor,OwnerScope scope,CompressionJobPayload payload,CancellationToken ct)
    {
        if(!actor.IsValid||actor.HouseholdId!=scope.HouseholdId||actor.UserId!=payload.RequestingUserId||
            !scope.IsValid||scope.Kind is not (ScopeKind.PrivateUser or ScopeKind.HouseholdLibrary)||
            !await authorizer.AuthorizeAsync(actor,scope,CompressionOperations.Create,payload.AssetId,ct))
            throw new MarbException(403,"compression_source_denied","Compression source is not permitted.");
        var current=await catalog.GetAsync(scope,payload.AssetId,ct);
        if(current is null||current.Id!=payload.AssetId||current.OwnerScope!=scope||current.State!="ready"||
            current.Version!=payload.AssetVersion||current.LogicalSizeBytes!=payload.SourceBytes||
            current.ContentHash is null||!BoundedIo.SameHash(current.ContentHash,payload.SourceSha256))
            throw new CompressionFailure("source_changed");
    }
    private static Principal Actor(AdmissionRow row)=>new(row.ActorId,row.Scope.HouseholdId,
        row.Payload.RequestingDeviceId,[],row.Payload.RequestingSessionId);
    private static bool Terminal(Job job)=>job.State is JobState.Succeeded or JobState.Failed or JobState.Cancelled;

    private void ValidateRequest(Principal actor,OwnerScope scope,CompressionJobPayload payload,string key,long temporary,long derivative)
    {
        payload.Policy.Validate(limits);
        if(payload.Policy.Mode==CompressionMode.PreserveOriginal||payload.AssetId==Guid.Empty||payload.AssetVersion<1||
            payload.SourceBytes<=0||payload.SourceBytes>limits.MaxInputBytes||!BoundedIo.IsSha256(payload.SourceSha256)||
            payload.RequestingUserId!=actor.UserId||payload.RequestingDeviceId!=actor.DeviceId||
            payload.RequestingSessionId!=actor.SessionId||payload.AdmissionId!=Guid.Empty||
            key.Length is <8 or >128||key.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not ('-' or '_' or '.'))||
            temporary!=checked(payload.SourceBytes+payload.Policy.MaxOutputBytes+CompressionArtifactStore.MetadataBudget)||
            derivative!=checked(payload.Policy.MaxOutputBytes+CompressionArtifactStore.MetadataBudget))
            throw new MarbException(400,"invalid_compression_request","Invalid compression admission.");
    }

    public async Task<Job> AdmitAsync(Principal principal,OwnerScope scope,CompressionJobPayload payload,
        string idempotencyKey,long temporaryBytes,long derivativeBytes,CancellationToken ct)
    {
        ValidateRequest(principal,scope,payload,idempotencyKey,temporaryBytes,derivativeBytes);
        await ReauthorizeAsync(principal,scope,payload,ct);
        var row=await journal.EnsureAsync(principal,scope,payload,idempotencyKey,temporaryBytes,derivativeBytes,ct);
        // Each reserve has its own durable checkpoint. If a process dies between
        // service commit and checkpoint, replay its deterministic key, never a new key.
        await journal.WithLockAsync(row.Id,async(c,tx,a)=>
        {
            if(a.Phase!="Preparing")return true;
            var temporary=await ReserveAsync(a,StorageClass.Temporary,ct);
            CheckReservation(a,temporary,StorageClass.Temporary,TimeSpan.FromSeconds(limits.TimeoutSeconds+300));
            await CompressionPublicationJournal.ExecuteAsync(c,tx,
                "UPDATE marb_compression.admissions SET temporary_id=@reservation,updated_at=clock_timestamp() WHERE id=@id",
                ct,("reservation",temporary.Id),("id",a.Id));
            return true;
        },ct);
        await journal.WithLockAsync(row.Id,async(c,tx,a)=>
        {
            if(a.Phase!="Preparing")return true;
            var temporary=await ReserveAsync(a,StorageClass.Temporary,ct);
            var derivative=await ReserveAsync(a,StorageClass.Derivative,ct);
            var minimum=TimeSpan.FromSeconds(limits.TimeoutSeconds+300);
            CheckReservation(a,temporary,StorageClass.Temporary,minimum);
            CheckReservation(a,derivative,StorageClass.Derivative,minimum);
            if(temporary.Id==derivative.Id)throw CompressionPublicationJournal.Fault();
            // Intent to enqueue is committed BEFORE calling the shared queue.
            await CompressionPublicationJournal.ExecuteAsync(c,tx,"""
                UPDATE marb_compression.admissions SET temporary_id=@temporary,derivative_id=@derivative,
                    phase='EnqueueRequested',updated_at=clock_timestamp() WHERE id=@id
                """,ct,("temporary",temporary.Id),("derivative",derivative.Id),("id",a.Id));
            return true;
        },ct);
        return await EnqueueAsync(row.Id,ct);
    }

    private async Task<Job> EnqueueAsync(Guid id,CancellationToken ct)=>
        await journal.WithLockAsync(id,async(c,tx,a)=>
        {
            if(a.JobId is Guid existing)
            {
                var replay=await queue.GetAsync(a.Scope,existing,ct)??throw CompressionPublicationJournal.Fault();
                VerifyJob(a,replay);return replay;
            }
            if(a.Phase!="EnqueueRequested")throw CompressionPublicationJournal.Conflict();
            // A prior queue call may have committed but lost its reply. Lookup never
            // enqueues or extends holds; bind even if the original session or hold
            // expired. A worker/terminal reconciler handles the actual job state.
            if(Lookup is { } lookup && await lookup.FindAsync(RequestFor(a),ct) is { } found)
            {
                VerifyJob(a,found);
                await BindJobAsync(c,tx,a,found.Id,ct);
                return found;
            }
            // Never create a new unreserved job after the original admission expired.
            var minimum=TimeSpan.FromSeconds(limits.TimeoutSeconds+300);
            CheckReservation(a,await ReserveAsync(a,StorageClass.Temporary,ct),StorageClass.Temporary,minimum);
            CheckReservation(a,await ReserveAsync(a,StorageClass.Derivative,ct),StorageClass.Derivative,minimum);
            await ReauthorizeAsync(Actor(a),a.Scope,a.Payload,ct);
            var job=await queue.EnqueueAsync(RequestFor(a),ct);
            VerifyJob(a,job);
            await BindJobAsync(c,tx,a,job.Id,ct);
            return job;
        },ct);

    private static void VerifyJob(AdmissionRow a,Job job)
    {
        if(job.Id==Guid.Empty||job.OwnerScope!=a.Scope||job.Type!=CompressionOperations.JobType||
            (a.JobId.HasValue&&a.JobId.Value!=job.Id))throw CompressionPublicationJournal.Fault();
    }
    private static async Task BindJobAsync(NpgsqlConnection c,NpgsqlTransaction tx,AdmissionRow a,Guid jobId,CancellationToken ct)
    {
        if(await CompressionPublicationJournal.ExecuteAsync(c,tx,"""
            UPDATE marb_compression.admissions SET job_id=@job,phase='Queued',updated_at=clock_timestamp()
            WHERE id=@id AND phase IN ('EnqueueRequested','Queued') AND (job_id IS NULL OR job_id=@job)
            """,ct,("id",a.Id),("job",jobId))!=1)
            throw CompressionPublicationJournal.Fault();
    }

    private static ReservationRequest ReservationFor(AdmissionRow a,StorageClass kind)=>
        new(a.Scope,kind==StorageClass.Temporary?a.TemporaryBytes:a.DerivativeBytes,
            kind,ReservationKey(a.Id,kind),ReservationLifetime);
    private Task<Reservation> ReserveAsync(AdmissionRow a,StorageClass kind,CancellationToken ct)=>
        quota.ReserveAsync(ReservationFor(a,kind),ct);
    private void CheckReservation(AdmissionRow a,Reservation r,StorageClass kind,TimeSpan minimum)
    {
        Guid? expected=kind==StorageClass.Temporary?a.TemporaryId:a.DerivativeId;
        long bytes=kind==StorageClass.Temporary?a.TemporaryBytes:a.DerivativeBytes;
        if(r.Id==Guid.Empty||r.Scope!=a.Scope||r.Class!=kind||r.Bytes!=bytes||
            r.IdempotencyKey!=ReservationKey(a.Id,kind)||(expected.HasValue&&r.Id!=expected.Value)||
            r.State!=ReservationState.Pending||r.ExpiresAt<clock.GetUtcNow()+minimum)
            throw new CompressionFailure("quota_reservation_invalid");
    }

    public async Task<AttemptBudget> BeginAttemptAsync(JobLease lease,CompressionJobPayload payload,
        long temporaryBytes,long derivativeBytes,TimeSpan minimumLifetime,CancellationToken ct)
    {
        string writerProtocol="host-v1";
        if(workspaceFence is ManagedArchiveWorkspaceFence managed)
        {
            managed.RequireHeld();
            if(payload.Policy.Mode!=CompressionMode.ReversibleArchive)
                throw new CompressionFailure("native_unavailable");
            writerProtocol=ManagedArchiveWorkspaceFence.Protocol;
        }
        if(payload.AdmissionId==Guid.Empty||lease.Job.Id==Guid.Empty||lease.Fence<=0||lease.WorkerId==Guid.Empty||
            lease.Job.Attempt<1||minimumLifetime<=TimeSpan.Zero||minimumLifetime>ReservationLifetime)
            throw CompressionPublicationJournal.Fault();
        // Persist a recovered queue ID before reauthorization/reservation checks.
        // A revoked or expired worker can then fail the actual job and the terminal
        // sweeper can release its held capacity. Do not lose the binding on failure.
        await journal.WithLockAsync(payload.AdmissionId,async(c,tx,a)=>
        {
            VerifyJob(a,lease.Job);
            if(a.Payload!=payload||a.Phase is not ("EnqueueRequested" or "Queued")||
                a.TemporaryBytes!=temporaryBytes||a.DerivativeBytes!=derivativeBytes)
                throw CompressionPublicationJournal.Fault();
            if(!await queue.RenewAsync(lease,TimeSpan.FromSeconds(45),null,ct))
                throw new CompressionFailure("lease_lost");
            if(a.JobId is null)await BindJobAsync(c,tx,a,lease.Job.Id,ct);
            return true;
        },ct);
        return await journal.WithLockAsync(payload.AdmissionId,async(c,tx,a)=>
        {
            VerifyJob(a,lease.Job);
            if(a.Phase!="Queued"||a.JobId!=lease.Job.Id||a.Payload!=payload)
                throw CompressionPublicationJournal.Fault();
            if(!await queue.RenewAsync(lease,TimeSpan.FromSeconds(45),null,ct))
                throw new CompressionFailure("lease_lost");
            await ReauthorizeAsync(Actor(a),a.Scope,payload,ct);
            if(await CompressionPublicationJournal.OpenAttemptAsync(c,tx,a.Id,ct) is not null)
                throw new MarbException(503,"compression_recovery_pending","A prior compression attempt requires cleanup.");
            if(await CompressionPublicationJournal.PublicationAsync(c,tx,a.Id,ct) is not null)
                throw CompressionPublicationJournal.Fault();
            var temp=await ReserveAsync(a,StorageClass.Temporary,ct);
            var derivative=await ReserveAsync(a,StorageClass.Derivative,ct);
            CheckReservation(a,temp,StorageClass.Temporary,minimumLifetime);
            CheckReservation(a,derivative,StorageClass.Derivative,minimumLifetime);
            if(a.TemporaryId!=temp.Id||a.DerivativeId!=derivative.Id||temp.Id==derivative.Id)
                throw CompressionPublicationJournal.Fault();
            var attempt=Guid.NewGuid();
            await CompressionPublicationJournal.ExecuteAsync(c,tx,"""
                INSERT INTO marb_compression.attempts(id,admission_id,job_id,attempt_number,worker_id,fence,writer_protocol)
                VALUES(@id,@admission,@job,@number,@worker,@fence,@protocol)
                """,ct,("id",attempt),("admission",a.Id),("job",lease.Job.Id),("number",lease.Job.Attempt),
                ("worker",lease.WorkerId),("fence",lease.Fence),("protocol",writerProtocol));
            return new AttemptBudget(attempt,temp,derivative);
        },ct);
    }

    public async Task<CompressionResult> CommitAsync(JobLease lease,CompressionJobPayload payload,AttemptBudget budget,
        string providerReference,ArtifactReceipt receipt,long accountedBytes,CancellationToken ct)
    {
        // The publisher must repeat these checks atomically with shared job, quota,
        // catalog, authorization and publication writes. A successful RPC alone proves nothing.
        await ReauthorizeAsync(new(payload.RequestingUserId,lease.Job.OwnerScope.HouseholdId,
            payload.RequestingDeviceId,[],payload.RequestingSessionId),lease.Job.OwnerScope,payload,ct);
        var context=new CompressionPublicationContext(lease,payload,budget,providerReference,receipt,accountedBytes);
        var returned=await publisher.PublishAsync(context,ct);
        var durable=await journal.GetCommittedAsync(lease.Job.OwnerScope,lease.Job.Id,ct);
        var job=await queue.GetAsync(lease.Job.OwnerScope,lease.Job.Id,ct);
        if(durable is null||durable!=returned||job?.State!=JobState.Succeeded)
            throw CompressionPublicationJournal.Fault();
        return durable;
    }

    public Task<CompressionResult?> GetCommittedAsync(OwnerScope scope,Guid jobId,CancellationToken ct)=>
        journal.GetCommittedAsync(scope,jobId,ct);

    private static bool Matches(AdmissionRow a,AttemptRow attempt,AttemptIntent intent)=>
        attempt.Id==intent.AttemptId&&attempt.AdmissionId==a.Id&&attempt.JobId==intent.JobId&&
        a.JobId==intent.JobId&&a.Scope==intent.Scope&&attempt.Fence==intent.Fence&&
        a.TemporaryId==intent.TemporaryReservationId&&a.DerivativeId==intent.DerivativeReservationId&&
        intent.ObjectId==attempt.Id;

    public async Task<RecoveryDecision> ResolveAttemptAsync(AttemptIntent intent,CancellationToken ct)
    {
        var id=await journal.FindAdmissionAsync(intent.AttemptId,ct);
        if(id is null)return RecoveryDecision.ActiveOrUnknown;
        return await journal.WithLockAsync(id.Value,async(c,tx,a)=>
        {
            var attempt=await CompressionPublicationJournal.AttemptAsync(c,tx,intent.AttemptId,ct);
            if(attempt is null||!Matches(a,attempt,intent))return RecoveryDecision.ActiveOrUnknown;
            if(workspaceFence is ManagedArchiveWorkspaceFence managed)
            {
                managed.RequireHeld();
                if(attempt.WriterProtocol!=ManagedArchiveWorkspaceFence.Protocol||
                   a.Payload.Policy.Mode!=CompressionMode.ReversibleArchive)
                    return RecoveryDecision.ActiveOrUnknown;
            }
            var publication=await CompressionPublicationJournal.PublicationAsync(c,tx,a.Id,ct);
            if(publication?.AttemptId==attempt.Id)
                return publication.Reference=="compression:v1:"+intent.ObjectId.ToString("N")&&
                    attempt.State is "Committed" or "CommittedCleaned"
                    ?RecoveryDecision.Committed:RecoveryDecision.ActiveOrUnknown;
            if(attempt.State is "Committed" or "CommittedCleaned")return RecoveryDecision.ActiveOrUnknown;
            var job=await queue.GetAsync(a.Scope,attempt.JobId,ct);
            if(job is null||(job.State==JobState.Running&&job.Attempt<=attempt.Number))
                return RecoveryDecision.ActiveOrUnknown;
            // Reap only after a host-enforced fence. Expired DB leases alone do not
            // prove that a native child or paused stale process stopped writing.
            if(!await workspaceFence.FenceAndConfirmQuiescentAsync(intent,ct))
                return RecoveryDecision.ActiveOrUnknown;
            if(attempt.State=="Active")
                await CompressionPublicationJournal.ExecuteAsync(c,tx,
                    "UPDATE marb_compression.attempts SET state='Abandoned',updated_at=clock_timestamp() WHERE id=@id",
                    ct,("id",attempt.Id));
            return RecoveryDecision.Abandoned;
        },ct);
    }

    public async Task FinishAttemptAsync(AttemptIntent intent,bool committed,CancellationToken ct)
    {
        var id=await journal.FindAdmissionAsync(intent.AttemptId,ct)??throw CompressionPublicationJournal.Fault();
        await journal.WithLockAsync(id,async(c,tx,a)=>
        {
            var attempt=await CompressionPublicationJournal.AttemptAsync(c,tx,intent.AttemptId,ct)??throw CompressionPublicationJournal.Fault();
            if(!Matches(a,attempt,intent))throw CompressionPublicationJournal.Fault();
            if(workspaceFence is ManagedArchiveWorkspaceFence managed)
            {
                managed.RequireHeld();
                if(attempt.WriterProtocol!=ManagedArchiveWorkspaceFence.Protocol||
                   a.Payload.Policy.Mode!=CompressionMode.ReversibleArchive)
                    throw CompressionPublicationJournal.Fault();
            }
            var publication=await CompressionPublicationJournal.PublicationAsync(c,tx,a.Id,ct);
            if(committed)
            {
                if(publication?.AttemptId!=attempt.Id||publication.Reference!="compression:v1:"+intent.ObjectId.ToString("N")||
                    attempt.State is not ("Committed" or "CommittedCleaned"))throw CompressionPublicationJournal.Fault();
                // Only after verified physical cleanup. Idempotent on a crash before
                // the journal update. The persistent derivative quota remains committed.
                await ReleaseAsync(a,intent.TemporaryReservationId,StorageClass.Temporary,ct);
                await MarkAsync(c,tx,attempt.Id,"CommittedCleaned",ct);
            }
            else
            {
                if(publication?.AttemptId==attempt.Id||attempt.State is "Committed" or "CommittedCleaned")
                    throw CompressionPublicationJournal.Fault();
                await MarkAsync(c,tx,attempt.Id,"Cleaned",ct);
                // Keep both pending holds for retry; terminal reconciliation releases
                // only when there is no unresolved writer or committed derivative.
            }
            return true;
        },ct);
    }

    private static Task<int> MarkAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid id,string state,CancellationToken ct)=>
        CompressionPublicationJournal.ExecuteAsync(c,tx,
            "UPDATE marb_compression.attempts SET state=@state,updated_at=clock_timestamp() WHERE id=@id",ct,("id",id),("state",state));

    private async Task ReleaseAsync(AdmissionRow a,Guid id,StorageClass kind,CancellationToken ct)
    {
        var released=await quota.ReleaseAsync(a.Scope,id,ct);
        if(released.Id!=id||released.Scope!=a.Scope||released.Class!=kind||
            released.IdempotencyKey!=ReservationKey(a.Id,kind)||released.State!=ReservationState.Released)
            throw CompressionPublicationJournal.Fault();
    }

    public async Task ReconcileAdmissionsAsync(CompressionArtifactStore store,int limit,CancellationToken ct)
    {
        if(workspaceFence is ManagedArchiveWorkspaceFence managed)managed.RequireHeld();
        foreach(var id in await journal.PendingAdmissionsAsync(limit,ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var recovery=await journal.WithLockAsync<AttemptIntent?>(id,async(c,tx,a)=>
                {
                    if(a.Phase=="Closed")return null;
                    if(a.Phase=="EnqueueRequested" && a.JobId is null && Lookup is { } lookup)
                    {
                        // Bind the existing exact job even if no worker has ever
                        // leased it. A cancelled queued job can now release holds.
                        // A negative lookup is not proof an interrupted enqueue RPC
                        // could never complete; retain ambiguous holds, never enqueue
                        // from maintenance and never release solely on absence.
                        var found=await lookup.FindAsync(RequestFor(a),ct);
                        if(found is not null)
                        {
                            VerifyJob(a,found);
                            await BindJobAsync(c,tx,a,found.Id,ct);
                            a=a with { JobId=found.Id, Phase="Queued" };
                        }
                    }
                    if(a.JobId is Guid jobId)
                    {
                        var job=await queue.GetAsync(a.Scope,jobId,ct);
                        if(job is not null)VerifyJob(a,job);
                        var attempt=await CompressionPublicationJournal.OpenAttemptAsync(c,tx,a.Id,ct);
                        if(attempt is not null)
                        {
                            if(a.TemporaryId is not Guid temp||a.DerivativeId is not Guid derivative)
                                throw CompressionPublicationJournal.Fault();
                            // The object UUID is derived from the durable attempt UUID.
                            // Therefore a crash before intent.json (or after its loss)
                            // still has an exact bounded recovery address, never a scan
                            // that guesses ownership from a path or an expired lease.
                            await TouchAsync(c,tx,a.Id,ct);
                            return new AttemptIntent(attempt.Id,attempt.JobId,a.Scope,attempt.Fence,
                                temp,derivative,attempt.Id,attempt.State=="Committed");
                        }
                        if(job is not null&&Terminal(job))
                        {
                            var publication=await CompressionPublicationJournal.PublicationAsync(c,tx,a.Id,ct);
                            if(job.State==JobState.Succeeded)
                            {
                                if(publication is null)throw CompressionPublicationJournal.Fault();
                                // The committed attempt has already released temporary bytes.
                                await CloseAsync(c,tx,a.Id,ct);return null;
                            }
                            if(publication is not null)throw CompressionPublicationJournal.Fault();
                            if(a.TemporaryId is not Guid temp||a.DerivativeId is not Guid derivative)
                                throw CompressionPublicationJournal.Fault();
                            await ReleaseAsync(a,temp,StorageClass.Temporary,ct);
                            await ReleaseAsync(a,derivative,StorageClass.Derivative,ct);
                            await CloseAsync(c,tx,a.Id,ct);return null;
                        }
                    }
                    else if(a.Phase=="Preparing"&&a.CreatedAt<=clock.GetUtcNow()-ReconcileAge)
                    {
                        // No durable enqueue intent exists. Release only known or
                        // positively located exact receipts, never allocate on recovery.
                        // A negative lookup is not proof an interrupted reserve RPC
                        // could never complete. Retain the unresolved intent for review.
                        bool resolved=true;
                        foreach(var kind in new[]{StorageClass.Temporary,StorageClass.Derivative})
                        {
                            var known=kind==StorageClass.Temporary?a.TemporaryId:a.DerivativeId;
                            if(known is null && reservationLookup is not null)
                            {
                                var request=ReservationFor(a,kind);
                                var found=await reservationLookup.FindAsync(request,ct);
                                if(found is not null)
                                {
                                    if(found.Scope!=a.Scope||found.Class!=kind||found.Bytes!=request.Bytes||
                                        found.IdempotencyKey!=request.IdempotencyKey||found.Id==Guid.Empty||
                                        found.State==ReservationState.Committed)throw CompressionPublicationJournal.Fault();
                                    known=found.Id;
                                }
                            }
                            if(known is Guid reservation)await ReleaseAsync(a,reservation,kind,ct);
                            else resolved=false;
                        }
                        if(resolved)await CloseAsync(c,tx,a.Id,ct);
                        else await TouchAsync(c,tx,a.Id,ct);
                        return null;
                    }
                    // Rotate bounded scan fairly. An EnqueueRequested row with no
                    // positive lookup is ambiguous; no unattended creation/release.
                    await TouchAsync(c,tx,a.Id,ct);
                    return null;
                },ct);
                if(recovery is not null)
                {
                    var decision=await ResolveAttemptAsync(recovery,ct);
                    if(decision==RecoveryDecision.ActiveOrUnknown)continue;
                    bool committed=decision==RecoveryDecision.Committed;
                    store.DeleteTemporary(recovery,committed);
                    await FinishAttemptAsync(recovery,committed,ct);
                    store.RemoveIntent(recovery);
                }
            }
            catch(Exception e) when(e is MarbException or CompressionFailure or IOException or UnauthorizedAccessException)
            {
                // Preserve capacity on uncertain cleanup. Rotate this row even on
                // failure so a damaged record cannot starve unrelated admissions.
                await journal.WithLockAsync(id,async(c,tx,a)=>{await TouchAsync(c,tx,a.Id,ct);return true;},ct);
            }
        }
    }
    private static Task<int> TouchAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid id,CancellationToken ct)=>
        CompressionPublicationJournal.ExecuteAsync(c,tx,
            "UPDATE marb_compression.admissions SET updated_at=clock_timestamp() WHERE id=@id",ct,("id",id));
    private static Task<int> CloseAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid id,CancellationToken ct)=>
        CompressionPublicationJournal.ExecuteAsync(c,tx,
            "UPDATE marb_compression.admissions SET phase='Closed',updated_at=clock_timestamp() WHERE id=@id",ct,("id",id));
}
