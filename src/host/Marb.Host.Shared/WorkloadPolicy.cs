namespace Marb.Host.Shared;

/// Game detection is conservative: one observed game enters Gaming immediately,
/// a continuous clear interval is required to leave it. Unknown detection fails closed.
public sealed class ProfileEvaluator(TimeProvider clock, TimeSpan clearDelay, int balancedConcurrency = 2)
{
    private readonly object sync = new();
    private long? lastGame;
    public PolicySnapshot Evaluate(ProfileMode requested, bool game, bool detectionAvailable, bool diskWritable)
    {
        if (!Enum.IsDefined(requested)) throw new ArgumentOutOfRangeException(nameof(requested));
        lock (sync)
        {
            var now = clock.GetTimestamp();
            if (game) lastGame = now;
            bool retained = lastGame is long previous && clock.GetElapsedTime(previous, now) < clearDelay;
            var effective = requested == ProfileMode.Auto
                ? (game || retained || !detectionAvailable ? ProfileMode.Gaming : ProfileMode.Balanced)
                : requested;
            return new(requested, effective, game || retained, detectionAvailable, diskWritable,
                effective == ProfileMode.Balanced && diskWritable ? Math.Max(0, balancedConcurrency) : 0,
                clock.GetUtcNow());
        }
    }
}

/// Per-worker-process bounded admission. Each worker must check again at safe
/// checkpoints and yield when policy changes; this is not a machine-wide semaphore.
public sealed class WorkloadGate(Func<CancellationToken, ValueTask<PolicySnapshot>> getPolicy,
    TimeProvider clock, TimeSpan maximumAge)
{
    private readonly object sync = new();
    private int active;

    public async ValueTask<IAsyncDisposable?> TryAcquireAsync(WorkloadKind kind, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var policy = await getPolicy(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var age = clock.GetUtcNow() - policy.ObservedAt;
        if (age < TimeSpan.FromSeconds(-5) || age > maximumAge || !policy.Allows(kind)) return null;
        if (kind is WorkloadKind.DirectPlay or WorkloadKind.EssentialUpload) return new Lease(null);
        lock (sync)
        {
            if (active >= policy.BackgroundConcurrency) return null;
            active++;
            return new Lease(() => { lock (sync) active--; });
        }
    }
    private sealed class Lease(Action? release) : IAsyncDisposable
    {
        private Action? callback = release;
        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref callback, null)?.Invoke();
            return ValueTask.CompletedTask;
        }
    }
}
