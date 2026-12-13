namespace Marb.Contracts;

/// Identity adapter (lane 08): validate current request/session, not merely VPN membership.
public interface ICurrentPrincipal
{
    ValueTask<Principal?> GetAsync(CancellationToken cancellationToken);
}
/// Resource checks must enforce current grants, household and operation; deny missing mappings.
/// A null resourceId requires authority over the whole scope, not merely one asset in it.
public interface IResourceAuthorizer
{
    ValueTask<bool> AuthorizeAsync(Principal principal, OwnerScope scope, string operation,
        Guid? resourceId, CancellationToken cancellationToken);
}
public interface IQuotaReservations
{
    Task<Reservation> ReserveAsync(ReservationRequest request, CancellationToken cancellationToken);
    Task<Reservation> CommitAsync(OwnerScope scope, Guid reservationId, long actualBytes, CancellationToken cancellationToken);
    Task<Reservation> ReleaseAsync(OwnerScope scope, Guid reservationId, CancellationToken cancellationToken);
    Task<StorageUsage> GetUsageAsync(OwnerScope scope, CancellationToken cancellationToken);
}
public interface IAssetCatalog
{
    Task<Asset> RegisterAsync(AssetRegistration registration, CancellationToken cancellationToken);
    Task<Asset?> GetAsync(OwnerScope scope, Guid id, CancellationToken cancellationToken);
    Task<Asset> UpdateAsync(OwnerScope scope, Guid id, long expectedVersion,
        long logicalSizeBytes, string state, string? contentHash, CancellationToken cancellationToken);
    Task<Page<Asset>> ListAsync(OwnerScope scope, string? cursor, int limit, CancellationToken cancellationToken);
    Task<CatalogUsage> GetUsageAsync(OwnerScope scope, CancellationToken cancellationToken);
}
/// Internal worker API. No arbitrary public job submission. External output commits must be
/// idempotent/fenced independently; a successful completion is an assertion of validated output.
public interface IJobQueue
{
    Task<Job> EnqueueAsync(JobRequest request, CancellationToken cancellationToken);
    Task<Job?> GetAsync(OwnerScope scope, Guid id, CancellationToken cancellationToken);
    Task<Page<Job>> ListAsync(OwnerScope scope, string? cursor, int limit, CancellationToken cancellationToken);
    Task<Job?> CancelAsync(OwnerScope scope, Guid id, CancellationToken cancellationToken);
    Task<JobLease?> TryLeaseAsync(Guid workerId, IReadOnlyCollection<string> types,
        TimeSpan duration, CancellationToken cancellationToken);
    Task<bool> RenewAsync(JobLease lease, TimeSpan duration, double? progress, CancellationToken cancellationToken);
    Task<bool> CompleteAsync(JobLease lease, JobCompletion completion, CancellationToken cancellationToken);
}
/// Optional read-only recovery seam. Identical scope/type/idempotency key and
/// request bytes resolve the original job; mismatched request is a conflict.
/// No job is created and no payload or lease secret is returned.
public interface IJobRequestLookup
{
    Task<Job?> FindAsync(JobRequest request,CancellationToken cancellationToken);
}
public interface IProviderHealth
{
    string CapabilityId { get; }
    ValueTask<Capability> CheckAsync(CancellationToken cancellationToken);
}
/// A permit is released by async disposal, including on cancellation.
public interface IWorkloadPolicy
{
    ValueTask<IAsyncDisposable?> TryAcquireAsync(string workload, int priority, CancellationToken cancellationToken);
}
public interface IOutbox
{
    Task<OutboxMessage?> TryLeaseAsync(string topic, TimeSpan duration, CancellationToken cancellationToken);
    Task<bool> AcknowledgeAsync(OutboxMessage message, CancellationToken cancellationToken);
}
public sealed class MarbException(int status, string code, string safeDetail) : Exception(safeDetail)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}
