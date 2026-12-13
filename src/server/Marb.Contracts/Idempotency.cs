namespace Marb.Contracts;

/// Actor is the authenticated user, never a caller-supplied identity.
/// Fingerprint is SHA-256 of the operation's canonical request representation.
/// Never store credentials, login/refresh responses or signed URLs in this ledger.
public sealed record IdempotencyRequest(OwnerScope Scope,Guid ActorId,string Operation,string Key,string Fingerprint);
public sealed record IdempotencyLease(Guid Id,long Fence,DateTimeOffset ExpiresAt);
public sealed record ReplayResponse(int StatusCode,string? JsonBody);
public enum IdempotencyState { Acquired, InProgress, Replay, RecoveryRequired }
public sealed record IdempotencyDecision(IdempotencyState State,IdempotencyLease? Lease,ReplayResponse? Response);

public interface IIdempotencyStore
{
    Task<IdempotencyDecision> BeginAsync(IdempotencyRequest request,TimeSpan duration,CancellationToken cancellationToken);
    Task<bool> RenewAsync(IdempotencyLease lease,TimeSpan duration,CancellationToken cancellationToken);
    Task<bool> CompleteAsync(IdempotencyLease lease,ReplayResponse response,CancellationToken cancellationToken);
    /// Caller must first reconcile/verify the prior external effect. Never blindly replay after expiry.
    Task<IdempotencyLease?> RecoverAsync(IdempotencyLease expiredLease,TimeSpan duration,CancellationToken cancellationToken);
}

/// Internal only. Caller must authorize the asset and scope before resolving a provider reference.
public interface IProviderAssetResolver
{
    Task<string?> ResolveAsync(OwnerScope scope,Guid assetId,string provider,CancellationToken cancellationToken);
}

/// A registered worker handles only its declared job type. Provider writes must be idempotent
/// and fenced by the JobLease; never report success until the output has been verified/committed.
public interface IJobHandler
{
    string JobType { get; }
    Task<JobCompletion> ExecuteAsync(JobLease lease,CancellationToken cancellationToken);
}
