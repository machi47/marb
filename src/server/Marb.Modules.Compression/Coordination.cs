using Marb.Contracts;
using Marb.Workers.Media;

namespace Marb.Modules.Compression;

public static class CompressionOperations
{
    public const string Provider = "compression";
    public const string JobType = "compression.prepare";
    public const string Create = "compression.create";
    public const string Read = "compression.read";
    public const string Workload = "compression";
}

public sealed record CompressionRequest(OwnerScope Scope, Guid AssetId, CompressionSpec Policy);
public sealed record CompressionJobPayload(Guid AssetId, long AssetVersion, long SourceBytes,
    string SourceSha256, Guid RequestingUserId, Guid RequestingDeviceId, Guid RequestingSessionId,
    CompressionSpec Policy, Guid AdmissionId = default);
public sealed record CompressionAdmission(Guid OriginalAssetId, bool OriginalRetained, Job? Job);
public sealed record CompressionResult(Guid JobId, Guid OriginalAssetId, Guid DerivativeAssetId,
    ArtifactReceipt Receipt, bool OriginalRetained);
public sealed record AttemptBudget(Guid AttemptId, Reservation Temporary, Reservation Derivative);
public enum RecoveryDecision { ActiveOrUnknown, Abandoned, Committed }

/// Implemented by the actual photo/media/file provider, not by guessed paths or engine IDs.
/// The returned snapshot is immutable for this attempt, scoped, version-bound and has
/// a trusted hash, length, original UTC timestamp, and paired-asset classification.
public interface ICompressionSource
{
    Task<SourceSnapshot> OpenAsync(Principal actor, OwnerScope scope, Guid assetId, long expectedVersion,
        CancellationToken ct);
}
public sealed record SourceSnapshot(Stream Content, OriginalInfo Info, IAsyncDisposable? Owner = null) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        try { await Content.DisposeAsync(); }
        finally { if (Owner is not null && !ReferenceEquals(Content, Owner)) await Owner.DisposeAsync(); }
    }
}

/// The host must read the authoritative current gaming/thermal/disk policy without acquiring
/// another slot. The worker also holds the shared IWorkloadPolicy permit for its whole attempt.
public interface ICompressionWorkloadSignal
{
    ValueTask<bool> MayContinueAsync(CancellationToken ct);
}

/// Cross-lane contract proposal #10. No default or development-success implementation.
/// The implementation MUST use the shared queue/catalog/quota ledger, enforce current
/// source/session/grants and serialize effects with the active fence. All calls are idempotent
/// under retry. It must not register payloads before the worker has sealed and verified them.
public interface ICompressionCoordinator
{
    /// Atomically admit or replay scoped Idempotency-Key (request hash mismatch => conflict).
    /// Reserve physical/logical capacity for temporary and derivative bytes before enqueue.
    /// Payload must match CompressionJobPayload exactly; JobType must be CompressionOperations.JobType.
    /// Persist original principal IDs, reservation/intent and actual queue Job.Id together
    /// or use a recoverable durable outbox. Never enqueue unreserved jobs.
    Task<Job> AdmitAsync(Principal principal, OwnerScope scope, CompressionJobPayload payload,
        string idempotencyKey, long temporaryBytes, long derivativeBytes, CancellationToken ct);

    /// Reauthorize the original session/user/device and source version, confirm live fence,
    /// renew/reacquire capacity for this attempt, prevent overlapping reservations from escaping
    /// accounting, and return pending reservations valid for the full attempt/cleanup window.
    Task<AttemptBudget> BeginAttemptAsync(JobLease lease, CompressionJobPayload payload,
        long temporaryBytes, long derivativeBytes, TimeSpan minimumLifetime, CancellationToken ct);

    /// Under the current lease fence and authorization, atomically/idempotently commit
    /// the derivative quota and catalog + original linkage for the sealed provider reference.
    /// A crash after external commit must replay the same result for (scope, job ID).
    /// This call MUST reject cancellation, stale fence, wrong scope/version or expired quota.
    /// Serialize shared job completion/cancellation with the commit (same transaction or an
    /// accepted commit-intent barrier). A job must not become Cancelled after a committed result.
    Task<CompressionResult> CommitAsync(JobLease lease, CompressionJobPayload payload,
        AttemptBudget budget, string providerReference, ArtifactReceipt receipt, long accountedBytes, CancellationToken ct);

    /// This lookup is internal, scoped; the worker must use it before retrying publication.
    /// A committed outcome has been validated/charged and is immutable.
    Task<CompressionResult?> GetCommittedAsync(OwnerScope scope, Guid jobId, CancellationToken ct);

    /// Authoritatively resolve attempt state. Abandoned means no writer can commit or modify
    /// its object; Committed means retain the object, ActiveOrUnknown means delete nothing.
    Task<RecoveryDecision> ResolveAttemptAsync(AttemptIntent intent, CancellationToken ct);

    /// Idempotently release temp reservation only after physical cleanup; derivative reservation
    /// released only on confirmed noncommit. On uncertain deletion/commit retain/reconcile.
    Task FinishAttemptAsync(AttemptIntent intent, bool committed, CancellationToken ct);
}
