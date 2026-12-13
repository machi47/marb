using System.Text.Json;
using Marb.Contracts;
using Marb.Workers.Media;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Marb.Modules.Compression;

public sealed class CompressionCapabilitySnapshot
{
    private NativeCapabilities? current;
    public NativeCapabilities? Current => Volatile.Read(ref current);
    public void Set(NativeCapabilities? value) => Volatile.Write(ref current, value);
}

/// One active attempt per process, shared host permit across providers, lease renewal on a
/// separate DI scope, bounded timeout and cancellation. Durable queue lives in lane 01.
public sealed class CompressionWorker(IServiceScopeFactory scopes, ProcessingLimits limits,
    CompressionStorageOptions options, CompressionCapabilitySnapshot capabilities,
    ILogger<CompressionWorker> log) : BackgroundService
{
    private readonly Guid workerId = Guid.NewGuid();
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(45);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private DateTimeOffset nextDiscovery = DateTimeOffset.MinValue;
    private int recoveryOffset;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOneAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                // Never emit provider paths, native stderr or private metadata.
                log.LogWarning("Compression worker iteration failed ({ErrorType})", e.GetType().Name);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private async Task RunOneAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var coordinator = CompressionModule.ResolveCoordinator(sp);
        var source = CompressionModule.ResolveSource(sp);
        var queue = sp.GetService<IJobQueue>();
        var workload = sp.GetService<IWorkloadPolicy>();
        var signal = sp.GetService<ICompressionWorkloadSignal>();
        if (coordinator is null || queue is null || string.IsNullOrWhiteSpace(options.RootPath))
        {
            capabilities.Set(null); return;
        }
        var store = new CompressionArtifactStore(options);
        // Managed mode is a cooperating single-writer protocol on an explicitly
        // configured host-local volume. The same scope owns the recovery proof.
        var managed=sp.GetService<ICompressionWorkspaceFence>() as ManagedArchiveWorkspaceFence;
        await using var writer=managed is null ? null : await managed.TryAcquireAsync(ct);
        if(managed is not null&&writer is null)return;
        // Reconcile a bounded number of old attempts, including cancellation/expired leases.
        // The coordinator is the sole authority on whether an object can be deleted.
        var pending = store.PendingIntents(recoveryOffset, 32, out int nextOffset);
        recoveryOffset = nextOffset;
        foreach (var intent in pending)
        {
            var decision = await coordinator.ResolveAttemptAsync(intent, ct);
            if (decision == RecoveryDecision.ActiveOrUnknown) continue;
            await CleanupAsync(store, coordinator, intent, decision == RecoveryDecision.Committed, ct);
        }
        if (coordinator is ICompressionMaintenance maintenance)
            await maintenance.ReconcileAdmissionsAsync(store, 16, ct);
        // Cleanup and terminal quota reconciliation run even if the source or host
        // admission policy is unavailable; expensive processing still fails closed.
        if (source is null || workload is null || signal is null)
        { capabilities.Set(null); return; }
        if (!await signal.MayContinueAsync(ct)) return;
        var permit = await workload.TryAcquireAsync(CompressionOperations.Workload, 0, ct);
        if (permit is null) return;
        await using (permit)
        {
            var lease = await queue.TryLeaseAsync(workerId, [CompressionOperations.JobType], Lease, ct);
            var codec = CompressionModule.CreateCodec(sp);
            if (codec is null) capabilities.Set(null);
            if (lease is null)
            {
                if (codec is not null && DateTimeOffset.UtcNow >= nextDiscovery)
                {
                    nextDiscovery = DateTimeOffset.UtcNow.AddMinutes(30);
                    await DiscoverAsync(codec, signal, ct);
                }
                return;
            }
            await ProcessAsync(queue, coordinator, source, store, codec, lease, ct);
        }
    }

    private async Task DiscoverAsync(NativeCodec codec, ICompressionWorkloadSignal signal, CancellationToken ct)
    {
        if (!await signal.MayContinueAsync(ct)) return;
        // Confine the synthetic smoke to an empty private workspace, never the whole object store.
        string workspace = Path.Combine(Path.GetFullPath(options.RootPath!), "smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var monitorStop = new CancellationTokenSource();
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var monitor = MonitorDiscoveryAsync(deadline, monitorStop.Token);
        try { capabilities.Set(await codec.DiscoverAsync(workspace, deadline.Token)); }
        catch (CompressionFailure) { capabilities.Set(null); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { capabilities.Set(null); }
        finally
        {
            monitorStop.Cancel();
            await monitor;
            Directory.Delete(workspace, recursive: true);
        }
    }

    private async Task MonitorDiscoveryAsync(CancellationTokenSource operation, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested && !operation.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stop);
                await using var scope = scopes.CreateAsyncScope();
                var signal = scope.ServiceProvider.GetRequiredService<ICompressionWorkloadSignal>();
                using var tick = CancellationTokenSource.CreateLinkedTokenSource(stop, operation.Token);
                tick.CancelAfter(TimeSpan.FromSeconds(5));
                if (!await signal.MayContinueAsync(tick.Token)) { operation.Cancel(); return; }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested || operation.IsCancellationRequested) { }
        catch (Exception) { operation.Cancel(); }
    }

    private async Task ProcessAsync(IJobQueue queue, ICompressionCoordinator coordinator,
        ICompressionSource sources, CompressionArtifactStore store, NativeCodec? codec,
        JobLease lease, CancellationToken stoppingToken)
    {
        CompressionAttempt? attempt = null;
        AttemptIntent? intent = null;
        bool committed = false, commitStarted = false, writerQuiescenceUnknown = false;
        var outcome = new JobCompletion(LeaseOutcome.Retry, "compression_interrupted", TimeSpan.FromSeconds(30));
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        operation.CancelAfter(TimeSpan.FromSeconds(limits.TimeoutSeconds+60));
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = HeartbeatAsync(lease, operation, heartbeatStop.Token);
        try
        {
            var payload = lease.Payload.Deserialize<CompressionJobPayload>(Json)
                ?? throw new CompressionFailure("invalid_job_payload");
            payload.Policy.Validate(limits);
            if(options.ManagedArchiveOnly&&payload.Policy.Mode!=CompressionMode.ReversibleArchive)
                throw new CompressionFailure("native_unavailable");
            if (payload.AssetId == Guid.Empty || payload.AssetVersion < 1 || payload.SourceBytes <= 0 ||
                payload.SourceBytes > limits.MaxInputBytes || !BoundedIo.IsSha256(payload.SourceSha256) ||
                payload.RequestingUserId == Guid.Empty || payload.RequestingDeviceId == Guid.Empty ||
                payload.RequestingSessionId == Guid.Empty || payload.Policy.Mode == CompressionMode.PreserveOriginal)
                throw new CompressionFailure("invalid_job_payload");
            var existing = await coordinator.GetCommittedAsync(lease.Job.OwnerScope, lease.Job.Id, operation.Token);
            if (existing is not null)
            {
                if (existing.JobId != lease.Job.Id || existing.OriginalAssetId != payload.AssetId ||
                    existing.DerivativeAssetId == Guid.Empty || !existing.OriginalRetained ||
                    existing.DerivativeAssetId == payload.AssetId ||
                    existing.Receipt.Mode != payload.Policy.Mode || existing.Receipt.OutputBytes <= 0 ||
                    existing.Receipt.OutputBytes > payload.Policy.MaxOutputBytes ||
                    !BoundedIo.IsSha256(existing.Receipt.OutputSha256) ||
                    existing.Receipt.InputBytes != payload.SourceBytes ||
                    !BoundedIo.SameHash(existing.Receipt.InputSha256, payload.SourceSha256))
                    throw new CompressionFailure("committed_result_mismatch");
                outcome = new(LeaseOutcome.Succeeded);
                return;
            }

            long temporary = checked(payload.SourceBytes + payload.Policy.MaxOutputBytes + CompressionArtifactStore.MetadataBudget);
            TimeSpan lifetime = TimeSpan.FromSeconds(limits.TimeoutSeconds + 300);
            var budget = await coordinator.BeginAttemptAsync(lease, payload, temporary,
                payload.Policy.MaxOutputBytes + CompressionArtifactStore.MetadataBudget, lifetime, operation.Token);
            ValidateBudget(budget, lease.Job.OwnerScope, temporary, payload.Policy.MaxOutputBytes + CompressionArtifactStore.MetadataBudget, lifetime);
            attempt = await store.BeginAsync(lease, budget, operation.Token);
            intent = attempt.Intent;
            var actor = new Principal(payload.RequestingUserId, lease.Job.OwnerScope.HouseholdId,
                payload.RequestingDeviceId, [], payload.RequestingSessionId);
            await using (var snapshot = await sources.OpenAsync(actor, lease.Job.OwnerScope, payload.AssetId,
                payload.AssetVersion, operation.Token))
            {
                if (snapshot.Info.Bytes != payload.SourceBytes ||
                    !BoundedIo.SameHash(snapshot.Info.Sha256, payload.SourceSha256))
                    throw new CompressionFailure("source_changed");
                var engine = new CompressionEngine(limits, codec);
                var artifact = await engine.PrepareAsync(snapshot.Content, snapshot.Info,
                    payload.Policy, attempt.Workspace, operation.Token);
                var sealedArtifact = await store.SealAsync(attempt, artifact, payload.AssetId, operation.Token);
                intent = sealedArtifact.Intent;
                operation.Token.ThrowIfCancellationRequested();
                // A last shared lease check narrows the race; the coordinator MUST fence its
                // own transaction independently. Do not claim success after lease loss.
                if (!await queue.RenewAsync(lease, Lease, 0.95, operation.Token))
                    throw new CompressionFailure("lease_lost");
                commitStarted = true;
                var result = await coordinator.CommitAsync(lease, payload, budget,
                    sealedArtifact.Reference, artifact.Receipt, sealedArtifact.AccountedBytes, operation.Token);
                if (result.JobId != lease.Job.Id || result.OriginalAssetId != payload.AssetId ||
                    result.DerivativeAssetId == Guid.Empty || !result.OriginalRetained ||
                    result.Receipt != artifact.Receipt)
                    throw new CompressionFailure("committed_result_mismatch");
                committed = true;
                outcome = new(LeaseOutcome.Succeeded);
            }
        }
        catch (OperationCanceledException)
        {
            outcome = new(LeaseOutcome.Retry, "compression_interrupted", TimeSpan.FromMinutes(1));
        }
        catch (CompressionFailure e)
        {
            writerQuiescenceUnknown = e.Code == "native_cleanup_failed";
            bool retry = e.Code is "lease_lost" or "native_timeout" or "processing_timeout" or "native_cleanup_failed";
            outcome = new(retry ? LeaseOutcome.Retry : LeaseOutcome.Failed, e.Code,
                retry ? TimeSpan.FromMinutes(1) : null);
        }
        catch (MarbException e)
        {
            outcome = new(e.Status is 429 or 503 ? LeaseOutcome.Retry : LeaseOutcome.Failed,
                e.Code, TimeSpan.FromMinutes(1));
        }
        catch (Exception e)
        {
            log.LogWarning("Compression attempt {JobId} failed ({ErrorType})", lease.Job.Id, e.GetType().Name);
            outcome = new(LeaseOutcome.Retry, "compression_failed", TimeSpan.FromMinutes(1));
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            // An ambiguous commit may have succeeded. Preserve its sealed object and journal;
            // next reconciliation resolves the outcome before deleting or releasing quota.
            if (intent is not null && !writerQuiescenceUnknown && (!commitStarted || committed))
            {
                try { await CleanupAsync(store, coordinator, intent, committed, cleanup.Token); }
                catch (Exception e) { log.LogWarning("Compression cleanup deferred ({ErrorType})", e.GetType().Name); }
            }
            heartbeatStop.Cancel();
            try { await heartbeat; } catch (OperationCanceledException) { }
            try
            {
                // A stale lease cannot complete; the next worker checks the durable commit record.
                bool accepted = await queue.CompleteAsync(lease, outcome, cleanup.Token);
                if (!accepted)
                {
                    var current = await queue.GetAsync(lease.Job.OwnerScope, lease.Job.Id, cleanup.Token);
                    if (current?.State != JobState.Succeeded || outcome.Outcome != LeaseOutcome.Succeeded)
                        log.LogInformation("Compression completion rejected for {JobId}; reconcile lease/commit", lease.Job.Id);
                }
            }
            catch (Exception e) { log.LogWarning("Compression completion deferred ({ErrorType})", e.GetType().Name); }
        }
    }

    private async Task HeartbeatAsync(JobLease lease, CancellationTokenSource operation, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested && !operation.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stop);
                await using var scope = scopes.CreateAsyncScope();
                var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
                var signal = scope.ServiceProvider.GetRequiredService<ICompressionWorkloadSignal>();
                using var tick = CancellationTokenSource.CreateLinkedTokenSource(stop, operation.Token);
                tick.CancelAfter(TimeSpan.FromSeconds(5));
                if (!await signal.MayContinueAsync(tick.Token) ||
                    !await queue.RenewAsync(lease, Lease, null, tick.Token))
                {
                    operation.Cancel(); return;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested || operation.IsCancellationRequested) { }
        catch (Exception e)
        {
            log.LogWarning("Compression lease or workload check failed ({ErrorType})", e.GetType().Name);
            operation.Cancel();
        }
    }

    private static void ValidateBudget(AttemptBudget budget, OwnerScope scope, long temp,
        long derivative, TimeSpan lifetime)
    {
        var now = DateTimeOffset.UtcNow;
        if (budget.AttemptId == Guid.Empty || budget.Temporary.Id == budget.Derivative.Id ||
            !Valid(budget.Temporary, StorageClass.Temporary, temp) ||
            !Valid(budget.Derivative, StorageClass.Derivative, derivative))
            throw new CompressionFailure("quota_reservation_invalid");
        bool Valid(Reservation r, StorageClass c, long bytes) =>
            r.Id != Guid.Empty && r.Scope == scope && r.Class == c && r.State == ReservationState.Pending &&
            r.Bytes >= bytes && r.ExpiresAt >= now + lifetime - TimeSpan.FromSeconds(10);
    }

    private static async Task CleanupAsync(CompressionArtifactStore store, ICompressionCoordinator coordinator,
        AttemptIntent intent, bool committed, CancellationToken ct)
    {
        store.DeleteTemporary(intent, committed);
        await coordinator.FinishAttemptAsync(intent, committed, ct);
        store.RemoveIntent(intent);
    }
}
