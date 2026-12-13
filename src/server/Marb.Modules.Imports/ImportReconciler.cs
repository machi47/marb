using Marb.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Marb.Modules.Imports;

/// Reconciles only known durable intents. No blind deletion of charged or
/// ambiguous output, no unscoped database queries, no second quota ledger.
internal sealed class ImportReconciler(IServiceScopeFactory scopes, IOptions<ImportOptions> options,
    ILogger<ImportReconciler> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        IEnumerator<string>? scan = null;
        IEnumerator<string>? admissions = null;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (options.Value.Ready)
                    {
                        admissions ??= ImportAdmission.Enumerate(options.Value.Root).GetEnumerator();
                        for (int i = 0; i < 16 && !stoppingToken.IsCancellationRequested; i++)
                        {
                            if (!admissions.MoveNext()) { admissions.Dispose(); admissions = null; break; }
                            try
                            {
                                var admission = await ImportAdmission.ReadAsync(admissions.Current, stoppingToken);
                                if (admission.Job is Guid jobId)
                                {
                                    await using var scope = scopes.CreateAsyncScope();
                                    var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
                                    var job = await queue.GetAsync(admission.Scope, jobId, stoppingToken);
                                    if (job?.Type == ImportModule.JobType)
                                        await ImportAdmission.LinkJobAsync(options.Value.Root, admission, stoppingToken);
                                }
                            }
                            catch (IOException) { }
                            catch (Exception e) when (e is not OperationCanceledException)
                            { log.LogWarning("Import admission linking deferred ({Type}).", e.GetType().Name); }
                        }
                        scan ??= ImportState.EnumerateIntents(options.Value.Root).GetEnumerator();
                        for (int i = 0; i < 32 && !stoppingToken.IsCancellationRequested; i++)
                        {
                            if (!scan.MoveNext()) { scan.Dispose(); scan = null; break; }
                            try
                            {
                                var intent = await ImportState.ReadAsync(scan.Current, stoppingToken);
                                await using var scope = scopes.CreateAsyncScope();
                                await ReconcileAsync(scope.ServiceProvider, options.Value.Root, intent, stoppingToken);
                            }
                            catch (IOException) { /* active lock or inaccessible storage: retry later */ }
                            catch (Exception e) when (e is not OperationCanceledException)
                            { log.LogWarning("Import reconciliation deferred ({Type}).", e.GetType().Name); }
                        }
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception e)
                {
                    scan?.Dispose(); scan = null;
                    admissions?.Dispose(); admissions = null;
                    log.LogWarning("Import reconciliation scan deferred ({Type}).", e.GetType().Name);
                }
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
        }
        finally { scan?.Dispose(); admissions?.Dispose(); }
    }

    internal static async Task ReconcileAsync(IServiceProvider services, string root, ImportIntent intent,
        CancellationToken ct)
    {
        var queue = services.GetRequiredService<IJobQueue>();
        var job = await queue.GetAsync(intent.Scope, intent.Job, ct);
        if (job?.Type != ImportModule.JobType || job.State is JobState.Queued or JobState.Running) return;
        await using var state = await ImportState.OpenAsync(root, intent, ct);
        if (state.Reconciled) return;
        if (job.State == JobState.Succeeded)
        {
            if (!state.ChargeStarted || state.HasSealed || state.HasFinal == state.HasCommitted) return;
            var catalog = services.GetRequiredService<IAssetCatalog>();
            var receipt = await ImportWorker.VerifyAsync(state.HasFinal ? state.Final : state.Committed,
                intent.MaxBytes, intent.ExpectedSha256, ct);
            if (await state.ReadAssetIdAsync(ct) is not Guid assetId) return;
            var asset = await catalog.GetAsync(intent.Scope, assetId, ct);
            if (asset is null || asset.Provider != "marb-import" || asset.ContentHash != receipt.Sha256 ||
                asset.LogicalSizeBytes != receipt.Bytes) return;
            if (asset.State is not ("pending" or "ready")) return;
            if (state.HasCommitted) state.ExposeSucceededOutput();
            if (asset.State == "pending")
                await catalog.UpdateAsync(intent.Scope, asset.Id, asset.Version, receipt.Bytes, "ready", receipt.Sha256, ct);
            state.DeleteStage();
            state.MarkReconciled();
            return;
        }
        if (job.State is not (JobState.Cancelled or JobState.Failed)) return;
        if (state.ChargeStarted || state.HasFinal || state.HasCommitted)
        {
            if (state.ChargeStarted && !state.HasFinal && !state.HasSealed &&
                (state.HasCommitted || await state.ReadCompensationAsync(ct) is not null))
                await ImportCompensation.ReconcileAsync(state, job,
                    services.GetRequiredService<IQuotaReservations>(),
                    services.GetRequiredService<IImportReservationGuard>(),
                    services.GetRequiredService<IAssetCatalog>(), ct);
            return;
        }
        state.DeleteUnchargedOutput();
        var quota = services.GetRequiredService<IQuotaReservations>();
        await quota.ReleaseAsync(intent.Scope, intent.Reservation, ct);
        state.MarkReconciled();
    }
}
