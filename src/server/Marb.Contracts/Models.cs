using System.Text.Json;
using System.Text.Json.Serialization;

namespace Marb.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<ScopeKind>))]
public enum ScopeKind { PrivateUser, HouseholdLibrary, Granted }
public sealed record OwnerScope(Guid HouseholdId, ScopeKind Kind, Guid ScopeId)
{
    [JsonIgnore]
    public bool IsValid => HouseholdId != Guid.Empty && ScopeId != Guid.Empty &&
        Enum.IsDefined(Kind) && (Kind != ScopeKind.HouseholdLibrary || ScopeId == HouseholdId);
}
public sealed record Principal(Guid UserId, Guid HouseholdId, Guid DeviceId,
    IReadOnlyCollection<string> Permissions, Guid SessionId)
{
    [JsonIgnore]
    public bool IsValid => UserId != Guid.Empty && HouseholdId != Guid.Empty &&
        DeviceId != Guid.Empty && SessionId != Guid.Empty && Permissions is not null;
}
[JsonConverter(typeof(JsonStringEnumConverter<CapabilityState>))]
public enum CapabilityState { Available, Degraded, Unavailable, Unsupported }
public sealed record Capability(string Id, CapabilityState State, string? Reason, string? Version);
public sealed record Server(Guid Id, string DisplayName, string ApiVersion, IReadOnlyList<Capability> Capabilities);
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor);
public sealed record Problem(string Type, string Title, int Status, string Code, string CorrelationId, string? Detail = null);
[JsonConverter(typeof(JsonStringEnumConverter<JobState>))]
public enum JobState { Queued, Running, Succeeded, Failed, Cancelled }
public sealed record Job(Guid Id, string Type, OwnerScope OwnerScope, JobState State,
    int Attempt, double? Progress, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    string? SafeErrorCode, bool CancellationRequested);
public sealed record JobRequest(string Type, OwnerScope OwnerScope, JsonElement Payload,
    string IdempotencyKey, int MaxAttempts = 3);
public sealed record JobLease(Job Job, Guid WorkerId, long Fence, DateTimeOffset ExpiresAt, JsonElement Payload);
[JsonConverter(typeof(JsonStringEnumConverter<LeaseOutcome>))]
public enum LeaseOutcome { Succeeded, Retry, Failed, Cancelled }
public sealed record JobCompletion(LeaseOutcome Outcome, string? SafeErrorCode = null,
    TimeSpan? RetryDelay = null);
public sealed record Asset(Guid Id, OwnerScope OwnerScope, string Kind, string Provider,
    long LogicalSizeBytes, string State, string? ContentHash, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, long Version);
/// Server-internal only: never serialize provider references in gateway responses.
public sealed record AssetRegistration(OwnerScope OwnerScope, string Kind, string Provider,
    string ProviderReference, long LogicalSizeBytes, string State, string? ContentHash = null);
public sealed record CatalogUsage(long AssetCount, long LogicalBytes);
[JsonConverter(typeof(JsonStringEnumConverter<StorageClass>))]
public enum StorageClass { Original, Derivative, Temporary }
[JsonConverter(typeof(JsonStringEnumConverter<ReservationState>))]
public enum ReservationState { Pending, Committed, Released, Expired }
public sealed record ReservationRequest(OwnerScope Scope, long Bytes, StorageClass Class,
    string IdempotencyKey, TimeSpan Lifetime);
public sealed record Reservation(Guid Id, OwnerScope Scope, long Bytes, StorageClass Class,
    DateTimeOffset ExpiresAt, ReservationState State, string IdempotencyKey);
public sealed record StorageUsage(OwnerScope Scope, long? LimitBytes, long OriginalBytes,
    long DerivativeBytes, long TemporaryBytes, long ReservedBytes, long? PhysicalFreeBytes,
    bool EnforcementAvailable);
public sealed record OutboxMessage(Guid Id, string Topic, Guid AggregateId,
    JsonElement Payload, DateTimeOffset CreatedAt, long Fence, DateTimeOffset LeaseExpiresAt);
