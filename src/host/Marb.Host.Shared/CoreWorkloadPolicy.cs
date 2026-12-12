using Marb.Contracts;

namespace Marb.Host.Shared;

/// Register one singleton per worker process in the actual composition root.
/// A priority value never overrides the host profile. The caller still owns
/// authorization, quota, provider health, and durable queue fencing.
public sealed class CoreWorkloadPolicy : IWorkloadPolicy
{
    private readonly IHostPlatform host;
    private readonly TimeProvider clock;
    private readonly TimeSpan maximumAge;
    private readonly IReadOnlyDictionary<string, WorkloadKind> mappings;
    private readonly WorkloadGate gate;

    public CoreWorkloadPolicy(IHostPlatform host, TimeProvider clock,
        IReadOnlyDictionary<string, WorkloadKind> mappings, TimeSpan? maximumAge = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(mappings);
        this.host = host;
        this.clock = clock;
        this.maximumAge = maximumAge ?? TimeSpan.FromSeconds(15);
        if (this.maximumAge <= TimeSpan.Zero || this.maximumAge > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(maximumAge));
        this.mappings = new Dictionary<string, WorkloadKind>(mappings, StringComparer.Ordinal);
        if (this.mappings.Count > 64 || this.mappings.Any(x => string.IsNullOrWhiteSpace(x.Key) || x.Key.Length > 80 || !Enum.IsDefined(x.Value)))
            throw new ArgumentException("Invalid workload mapping.", nameof(mappings));
        gate = new WorkloadGate(ReadPolicyAsync, clock, this.maximumAge);
    }

    public ValueTask<IAsyncDisposable?> TryAcquireAsync(string workload, int priority, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return workload is not null && mappings.TryGetValue(workload, out var kind)
            ? gate.TryAcquireAsync(kind, ct)
            : ValueTask.FromResult<IAsyncDisposable?>(null);
    }

    // Used at safe processing checkpoints while holding the original permit, NOT
    // another admission slot. Lane 07 may wrap this in ICompressionWorkloadSignal.
    public async ValueTask<bool> MayContinueAsync(string workload, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (workload is null || !mappings.TryGetValue(workload, out var kind)) return false;
        var policy = await ReadPolicyAsync(ct).ConfigureAwait(false);
        var age = clock.GetUtcNow() - policy.ObservedAt;
        return age >= TimeSpan.FromSeconds(-5) && age <= maximumAge && policy.Allows(kind) &&
            (kind is WorkloadKind.DirectPlay or WorkloadKind.EssentialUpload || policy.BackgroundConcurrency > 0);
    }

    private async ValueTask<PolicySnapshot> ReadPolicyAsync(CancellationToken ct)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            var state = await host.GetStatusAsync(deadline.Token).AsTask().WaitAsync(deadline.Token).ConfigureAwait(false);
            var age = clock.GetUtcNow() - state.ObservedAt;
            if (state.Initialized && age >= TimeSpan.FromSeconds(-5) && age <= maximumAge)
                return state.Policy;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or OperationCanceledException or System.Text.Json.JsonException)
        { }
        ct.ThrowIfCancellationRequested();
        // Missing host cannot certify writes/expensive work. Direct play is read-only;
        // its authorization and actual provider availability remain separate checks.
        return new(ProfileMode.Auto, ProfileMode.Paused, false, false, false, 0, clock.GetUtcNow());
    }
}
