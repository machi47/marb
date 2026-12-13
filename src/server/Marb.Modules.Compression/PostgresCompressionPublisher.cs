using System.Data;
using System.Text.Json;
using Marb.Contracts;
using Marb.Persistence;
using Marb.Workers.Media;
using Npgsql;

namespace Marb.Modules.Compression;

/// Lane 08 transaction participant: no independently committed side effects.
/// Both calls use the supplied local transaction. Authorize must hold the identity,
/// session, grant and provider-binding fences through commit. Charge must hold the
/// ledger fence and check live exact temporary/derivative holds, verified scope
/// coverage and actual bytes; leave temporary pending until physical cleanup.
/// No substitute implementation based on independent IQuotaReservations.CommitAsync.
public interface ICompressionPublicationSecurity
{
    Task AuthorizeWithinAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,
        Principal actor,Asset source,string sourceReadOperation,CancellationToken ct);
    Task<Reservation> CommitDerivativeWithinAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,
        AttemptBudget budget,long actualBytes,CancellationToken ct);
}

/// Production transaction orchestrator consuming the exact lane 01 public APIs
/// integrated at 1cdfc599. The lane 08 participant remains mandatory, supplied by
/// composition only once its transaction/lock semantics have been qualified.
public sealed class PostgresCompressionPublisher(NpgsqlDataSource db,IAssetCatalog catalog,
    IJobQueue queue,ICompressionPublicationSecurity security) : ICompressionPublicationTransaction
{
    public async Task<CompressionResult> PublishAsync(CompressionPublicationContext context,CancellationToken ct)
    {
        var lease=context.Lease;var payload=context.Payload;
        var owner=lease.Job.OwnerScope;
        if(!owner.IsValid||lease.Job.Type!=CompressionOperations.JobType||payload.AdmissionId==Guid.Empty||
            payload.RequestingUserId==Guid.Empty||payload.RequestingDeviceId==Guid.Empty||
            payload.RequestingSessionId==Guid.Empty)
            throw CompressionPublicationJournal.Fault();
        // Read an observation before any locks; the authoritative row will be
        // locked and compared inside the transaction. Never perform network or
        // filesystem I/O while holding publication locks.
        var observed=await catalog.GetAsync(owner,payload.AssetId,ct);
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await CompressionPublicationJournal.LockForPublicationAsync(c,tx,context,ct);
        var replay=await CompressionPublicationJournal.ReplayWithinAsync(c,tx,context,ct);
        if(replay is not null)
        {
            // Journal result and job completion were committed together. Detect
            // unexpected external corruption rather than recharging or recreating.
            var job=await queue.GetAsync(owner,lease.Job.Id,ct);
            if(job?.State!=JobState.Succeeded||job.OwnerScope!=owner||job.Type!=CompressionOperations.JobType)
                throw CompressionPublicationJournal.Fault();
            await tx.CommitAsync(ct);
            return replay;
        }
        // Accepted owner ordering (#10): journal -> authoritative job row ->
        // security lock/actor -> source row -> quota -> catalog/outbox -> journal
        // result -> reauthorize -> terminal job -> commit.
        var active=await PostgresJobQueue.LockActiveForPublicationAsync(c,tx,lease,ct);
        var stored=active.Payload.Deserialize<CompressionJobPayload>(CompressionPublicationJournal.Json);
        if(stored is null||stored!=payload||active.Job.OwnerScope!=owner||
            active.Job.Type!=CompressionOperations.JobType)
            throw CompressionPublicationJournal.Fault();
        ValidateSource(observed,owner,stored);
        var actor=new Principal(stored.RequestingUserId,owner.HouseholdId,stored.RequestingDeviceId,[],stored.RequestingSessionId);
        string readOperation=CatalogCompressionSource.SourceReadOperation(observed!.Provider);
        await security.AuthorizeWithinAsync(c,tx,actor,observed,readOperation,ct);
        var original=await PostgresAssetCatalog.GetForUpdateAsync(c,tx,owner,stored.AssetId,ct);
        ValidateSource(original,owner,stored);
        if(original!=observed)throw new CompressionFailure("source_changed");

        var charged=await security.CommitDerivativeWithinAsync(c,tx,context.Budget,context.AccountedBytes,ct);
        var expected=context.Budget.Derivative;
        if(charged.Id!=expected.Id||charged.Scope!=owner||charged.Class!=StorageClass.Derivative||
            charged.Bytes!=expected.Bytes||charged.IdempotencyKey!=expected.IdempotencyKey||
            charged.State!=ReservationState.Committed)
            throw CompressionPublicationJournal.Fault();

        var receipt=context.Receipt;
        var kind=receipt.Mode switch
        {
            CompressionMode.ReversibleArchive=>"archive",
            CompressionMode.PixelLossless=>"image",
            CompressionMode.VideoQuality or CompressionMode.VideoBitrate or CompressionMode.VideoDownscale=>"video",
            _=>throw CompressionPublicationJournal.Fault()
        };
        var derivative=await PostgresAssetCatalog.RegisterWithinAsync(c,tx,
            new AssetRegistration(owner,kind,CompressionOperations.Provider,context.ProviderReference,
                receipt.OutputBytes,"ready",receipt.OutputSha256),ct);
        if(derivative.Id==payload.AssetId||derivative.OwnerScope!=owner||
            derivative.Provider!=CompressionOperations.Provider||derivative.State!="ready"||
            derivative.LogicalSizeBytes!=receipt.OutputBytes||
            !BoundedIo.SameHash(derivative.ContentHash!,receipt.OutputSha256))
            throw CompressionPublicationJournal.Fault();
        var result=await CompressionPublicationJournal.RecordAsync(c,tx,context,derivative.Id,ct);
        // Recheck time-based session/grant expiry immediately before success;
        // the transaction already holds the security mutation lock.
        await security.AuthorizeWithinAsync(c,tx,actor,original!,readOperation,ct);
        var completed=await PostgresJobQueue.CompletePublicationAsync(c,tx,active,ct);
        if(completed.Id!=lease.Job.Id||completed.OwnerScope!=owner||completed.State!=JobState.Succeeded)
            throw CompressionPublicationJournal.Fault();
        await tx.CommitAsync(ct);
        return result;
    }

    private static void ValidateSource(Asset? source,OwnerScope owner,CompressionJobPayload payload)
    {
        if(source is null||source.OwnerScope!=owner||source.Id!=payload.AssetId||
            source.State!="ready"||source.Version!=payload.AssetVersion||
            source.LogicalSizeBytes!=payload.SourceBytes||
            !BoundedIo.SameHash(source.ContentHash!,payload.SourceSha256))
            throw new CompressionFailure("source_changed");
    }
}
