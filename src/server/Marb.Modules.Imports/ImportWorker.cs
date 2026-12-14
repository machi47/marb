using System.Security.Cryptography;
using System.Text.Json;
using Marb.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Marb.Modules.Imports;

public sealed class ImportWorker(IServiceScopeFactory scopes, IOptions<ImportOptions> options,
    BoundedDownload download, ImportProbe probe, ILogger<ImportWorker> log) : BackgroundService
{
    private readonly Guid workerId = Guid.NewGuid();
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(90);
    internal sealed record Receipt(long Bytes, string Sha256, string Extension, string Kind);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (options.Value.Ready)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var sp = scope.ServiceProvider;
                    if (sp.GetRequiredService<IImportReservationGuard>().IsConfigured &&
                        sp.GetRequiredService<IImportSourceProtector>().IsConfigured &&
                        sp.GetService<IWorkloadPolicy>() is { } policy)
                    {
                        await using var permit = await policy.TryAcquireAsync("media.url_import", 10, stoppingToken);
                        if (permit is not null)
                        {
                            var queue = sp.GetRequiredService<IJobQueue>();
                            var lease = await queue.TryLeaseAsync(workerId, [ImportModule.JobType], LeaseDuration, stoppingToken);
                            if (lease is not null) { await ProcessAsync(sp, queue, lease, stoppingToken); continue; }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogWarning("Import polling failed ({Type}).", e.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    internal async Task ProcessAsync(IServiceProvider sp, IJobQueue queue, JobLease lease, CancellationToken stop)
    {
        var config = options.Value;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromMinutes(config.TimeoutMinutes));
        var ct = deadline.Token;
        var owner = lease.Job.OwnerScope;
        var quota = sp.GetRequiredService<IQuotaReservations>();
        var guard = sp.GetRequiredService<IImportReservationGuard>();
        var catalog = sp.GetRequiredService<IAssetCatalog>();
        var auth = sp.GetRequiredService<IResourceAuthorizer>();
        ImportPayload? input = null;
        ImportState? state = null;
        long bytes = 0;
        // Monitor only lease state; quota checks are serialized by the actual ledger
        // and are performed before each bounded write interval.
        var leaseMonitor = MonitorAsync();
        try
        {
            input = lease.Payload.Deserialize<ImportPayload>() ??
                throw new MarbException(400, "import_invalid_payload", "Invalid import request.");
            if (owner.Kind != ScopeKind.PrivateUser || owner.ScopeId != input.UserId ||
                input.MaxBytes < 16 || input.MaxBytes > config.MaxBytes ||
                !ImportAdmission.ValidDigest(input.AdmissionDigest) ||
                input.ProtectedUrl is not { Length: > 0 and <= 16384 } ||
                input.ReservationId == Guid.Empty ||
                (input.ExpectedSha256 is not null && !ImportAdmission.ValidDigest(input.ExpectedSha256)))
                throw new MarbException(403, "import_scope", "Import scope is invalid.");
            var principal = new Principal(input.UserId, owner.HouseholdId, input.DeviceId, [], input.SessionId);
            var intent = new ImportIntent(owner.HouseholdId, owner.ScopeId, lease.Job.Id,
                input.ReservationId, input.MaxBytes, input.ExpectedSha256);
            state = await ImportState.OpenAsync(config.Root, intent, ct);
            await CheckLeaseAsync(); await RequireCurrentAsync();
            if (state.Reconciled) throw new MarbException(409, "import_state_conflict", "Import was reconciled.");
            Receipt receipt;
            if (state.HasFinal)
                throw new MarbException(409, "import_state_conflict", "Visible output on a running job requires reconciliation.");
            if (state.HasCommitted && state.HasSealed)
                throw new MarbException(409, "import_state_conflict", "Conflicting import output requires reconciliation.");
            if (!state.HasCommitted && !state.HasSealed)
            {
                if (state.ChargeStarted)
                    throw new MarbException(409, "import_state_conflict", "Charged output is missing.");
                await guard.EnsurePendingAsync(owner, input.ReservationId, ct);
                var protectedSource = sp.GetRequiredService<IImportSourceProtector>();
                var uri = PublicNetwork.Parse(protectedSource.Unprotect(owner, input.AdmissionDigest,
                    input.ProtectedUrl), config.AllowHttp);
                var stage = state.PrepareStage();
                var temporary = Path.Combine(stage, "payload.tmp");
                var sinceQuota = System.Diagnostics.Stopwatch.StartNew();
                var result = await download.DownloadAsync(uri, temporary, input.MaxBytes, input.ExpectedSha256,
                    config.AllowHttp, async (n, token) =>
                    {
                        Interlocked.Exchange(ref bytes, n);
                        if (sinceQuota.Elapsed >= TimeSpan.FromSeconds(10))
                        {
                            await guard.EnsurePendingAsync(owner, input.ReservationId, token);
                            await RequireCurrentAsync();
                            sinceQuota.Restart();
                        }
                    }, ct);
                var kind = await probe.ValidateAsync(config, temporary, result.Bytes, result.Extension, ct);
                receipt = new(result.Bytes, result.Sha256, result.Extension, kind);
                File.Move(temporary, Path.Combine(stage, "media" + receipt.Extension));
                await using (var f = new FileStream(Path.Combine(stage, "receipt.json"), FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
                {
                    await JsonSerializer.SerializeAsync(f, receipt, cancellationToken: ct);
                    await f.FlushAsync(ct); f.Flush(true);
                }
                await CheckLeaseAsync(); await RequireCurrentAsync();
                await guard.EnsurePendingAsync(owner, input.ReservationId, ct);
                state.Seal();
            }
            if (state.HasCommitted && !state.ChargeStarted)
                throw new MarbException(409, "import_state_conflict", "Unjournaled output requires explicit reconciliation.");
            receipt = await VerifyAsync(state.HasCommitted ? state.Committed : state.Sealed, input.MaxBytes, input.ExpectedSha256, ct);
            await CheckLeaseAsync(); await RequireCurrentAsync();
            if (!state.ChargeStarted)
            {
                await guard.EnsurePendingAsync(owner, input.ReservationId, ct);
                state.MarkChargeStarted();
            }
            // The durable marker precedes the ambiguous DB operation. Once written,
            // cancellation cannot release this hold blindly. A retry uses the same
            // immutable verified bytes and the same idempotent reservation commit.
            await quota.CommitAsync(owner, input.ReservationId, receipt.Bytes, ct);
            await CheckLeaseAsync(); await RequireCurrentAsync();
            if (!state.HasCommitted) state.CommitOutput();
            Asset asset;
            if (await state.ReadAssetIdAsync(ct) is Guid id)
            {
                asset = await catalog.GetAsync(owner, id, ct) ??
                    throw new MarbException(409, "import_asset_missing", "Import registration is missing.");
            }
            else
            {
                asset = await catalog.RegisterAsync(new AssetRegistration(owner, receipt.Kind, "marb-import",
                    lease.Job.Id.ToString("N"), receipt.Bytes, "pending", receipt.Sha256), ct);
                await state.WriteAssetIdAsync(asset.Id, ct);
            }
            if (asset.Provider != "marb-import" || asset.ContentHash != receipt.Sha256 ||
                asset.LogicalSizeBytes != receipt.Bytes || asset.Kind != receipt.Kind || asset.State != "pending")
                throw new MarbException(409, "import_asset_conflict", "Import registration requires reconciliation.");
            await CheckLeaseAsync(); await RequireCurrentAsync();
            if (await queue.CompleteAsync(lease, new JobCompletion(LeaseOutcome.Succeeded), ct))
            {
                // The verified/charged bytes and pending asset already exist.
                // Only the succeeded job may expose bytes to the library mount.
                // If interrupted, the reconciler completes the same promotion.
                state.ExposeSucceededOutput();
                await catalog.UpdateAsync(owner, asset.Id, asset.Version, receipt.Bytes, "ready", receipt.Sha256, ct);
                state.DeleteStage(); state.MarkReconciled();
            }
            else log.LogWarning("Import {Job} charged but completion lease lost; retained for reconciliation.", lease.Job.Id);

            async Task RequireCurrentAsync()
            {
                if (!await auth.AuthorizeAsync(principal, owner, "imports.write", null, ct))
                    throw new MarbException(403, "import_revoked", "Import permission was revoked.");
            }
        }
        catch (Exception e)
        {
            var code = e is MarbException m ? m.Code : e is OperationCanceledException ?
                "import_interrupted" : "import_io_failure";
            log.LogWarning("Import {Job}: {Code}.", lease.Job.Id, code);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                var current = await queue.GetAsync(owner, lease.Job.Id, cleanup.Token);
                if (current?.State != JobState.Succeeded)
                {
                    var cancelled = current?.CancellationRequested == true;
                    var retry = !cancelled && (e is not MarbException || (e is MarbException me && me.Status >= 500));
                    var outcome = cancelled ? LeaseOutcome.Cancelled : retry ? LeaseOutcome.Retry : LeaseOutcome.Failed;
                    // Under the same file lock, delete only unsealed scratch before
                    // terminal completion; never release quota while bytes remain.
                    if (state is not null) state.DeleteStage();
                    var completed = await queue.CompleteAsync(lease, new JobCompletion(outcome, code), cleanup.Token);
                    if (completed && state is not null && !state.ChargeStarted && !state.HasFinal && !state.HasCommitted)
                    {
                        var after = await queue.GetAsync(owner, lease.Job.Id, cleanup.Token);
                        if (after?.State is JobState.Failed or JobState.Cancelled)
                        {
                            state.DeleteUnchargedOutput();
                            await quota.ReleaseAsync(owner, state.Intent.Reservation, cleanup.Token);
                            state.MarkReconciled();
                        }
                    }
                }
            }
            catch (Exception failure) { log.LogWarning("Import cleanup deferred ({Type}).", failure.GetType().Name); }
        }
        finally
        {
            await deadline.CancelAsync();
            try { await leaseMonitor; } catch (OperationCanceledException) { }
            if (state is not null) await state.DisposeAsync();
        }

        async Task CheckLeaseAsync()
        {
            ct.ThrowIfCancellationRequested();
            if (!await queue.RenewAsync(lease, LeaseDuration, input is null ? null :
                Math.Min(0.99, (double)Interlocked.Read(ref bytes) / input.MaxBytes), ct))
                throw new OperationCanceledException("Import lease lost.", ct);
        }
        async Task MonitorAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
                while (await timer.WaitForNextTickAsync(ct)) await CheckLeaseAsync();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch { await deadline.CancelAsync(); }
        }
    }

    internal static async Task<(Receipt Receipt, string Path)> OpenOutputAsync(ImportOptions options,
        OwnerScope owner, Guid job, CancellationToken ct)
    {
        if (!options.StorageReady || owner.Kind != ScopeKind.PrivateUser || job == Guid.Empty)
            throw new MarbException(503, "imports_unavailable", "Import storage is unavailable.");
        var root = Path.GetFullPath(options.Root);
        for (var parent = new DirectoryInfo(root); parent is not null; parent = parent.Parent)
            ImportState.RejectLink(parent.FullName);
        foreach (var component in new[] { owner.HouseholdId.ToString("N"), owner.ScopeId.ToString("N"), job.ToString("N") })
        {
            root = Path.Combine(root, component);
            if (!Directory.Exists(root)) throw new MarbException(404, "import_output_missing", "Import output is missing.");
            ImportState.RejectLink(root);
        }
        var receipt = await VerifyAsync(root, options.MaxBytes, null, ct);
        return (receipt, Path.Combine(root, "media" + receipt.Extension));
    }
    internal static async Task<Receipt> VerifyAsync(string directory, long limit, string? expected, CancellationToken ct)
    {
        ImportState.RejectLink(directory);
        var receiptPath = Path.Combine(directory, "receipt.json");
        ImportState.RejectLink(receiptPath);
        if (new FileInfo(receiptPath).Length is < 1 or > 4096) throw new IOException("Invalid receipt size.");
        var receipt = JsonSerializer.Deserialize<Receipt>(await File.ReadAllTextAsync(receiptPath, ct))
            ?? throw new IOException("Missing receipt.");
        if (receipt.Extension is not (".mp4" or ".mkv" or ".flac" or ".mp3" or ".wav" or ".ogg") ||
            receipt.Kind is not ("video" or "audio") || receipt.Bytes < 1 || receipt.Bytes > limit ||
            receipt.Sha256 is null || receipt.Sha256.Length != 64 || !receipt.Sha256.All(Uri.IsHexDigit))
            throw new IOException("Invalid receipt.");
        var file = Path.Combine(directory, "media" + receipt.Extension);
        ImportState.RejectLink(file);
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length != receipt.Bytes) throw new IOException("Import size mismatch.");
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
        if (hash != receipt.Sha256 || (expected is not null && hash != expected))
            throw new IOException("Import hash mismatch.");
        return receipt;
    }
}
