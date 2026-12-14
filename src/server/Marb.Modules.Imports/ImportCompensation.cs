using Marb.Contracts;

namespace Marb.Modules.Imports;

internal sealed record ImportCompensationRecord(Guid Job, Guid AssetId, string Terminal,
    ImportWorker.Receipt Receipt, DateTimeOffset? DeletionObservedAt = null)
{
    public bool ValidFor(ImportIntent intent) =>
        Job == intent.Job && AssetId != Guid.Empty && Terminal is "cancelled" or "failed" &&
        Receipt is not null && Receipt.Bytes > 0 && Receipt.Bytes <= intent.MaxBytes &&
        ImportAdmission.ValidDigest(Receipt.Sha256) &&
        (intent.ExpectedSha256 is null || Receipt.Sha256 == intent.ExpectedSha256) &&
        Receipt.Kind is "video" or "audio" &&
        Receipt.Extension is ".mp4" or ".mkv" or ".flac" or ".mp3" or ".wav" or ".ogg" &&
        (DeletionObservedAt is null || DeletionObservedAt.Value.Offset == TimeSpan.Zero);
}

/// Only confirmed charged, never-visible output can be compensated. Hold the
/// per-job filesystem lock throughout. An ambiguous sealed charge, a visible
/// output, or inconsistent asset/receipt is retained for explicit review.
internal static class ImportCompensation
{
    internal static async Task ReconcileAsync(ImportState state, Job job, IQuotaReservations quota,
        IImportReservationGuard guard, IAssetCatalog catalog, CancellationToken ct)
    {
        var intent = state.Intent;
        if (!guard.IsConfigured || state.Reconciled || !state.ChargeStarted || state.HasFinal ||
            state.HasSealed || job.Id != intent.Job || job.OwnerScope != intent.Scope ||
            job.Type != ImportModule.JobType || job.State is not (JobState.Cancelled or JobState.Failed))
            return;
        var terminal = job.State == JobState.Cancelled ? "cancelled" : "failed";
        var compensation = await state.ReadCompensationAsync(ct);
        if (compensation is null)
        {
            if (!state.HasCommitted) return;
            var receipt = await ImportWorker.VerifyAsync(state.Committed, intent.MaxBytes, intent.ExpectedSha256, ct);
            // Committed directory is reached only after the original quota charge.
            // Confirm/replay that exact charge; never guess an expired reservation.
            var reservation = await quota.CommitAsync(intent.Scope, intent.Reservation, receipt.Bytes, ct);
            if (reservation.Id != intent.Reservation || reservation.Scope != intent.Scope ||
                reservation.State != ReservationState.Committed) throw Conflict();
            Asset asset;
            if (await state.ReadAssetIdAsync(ct) is Guid id)
                asset = await catalog.GetAsync(intent.Scope, id, ct) ?? throw Conflict();
            else
            {
                // Also recovers an interrupted registration response through the
                // core's idempotent provider reference. This row is never ready.
                asset = await catalog.RegisterAsync(new AssetRegistration(intent.Scope, receipt.Kind,
                    "marb-import", intent.Job.ToString("N"), receipt.Bytes, "pending", receipt.Sha256), ct);
                await state.WriteAssetIdAsync(asset.Id, ct);
            }
            if (!Pending(asset, intent, receipt)) throw Conflict();
            compensation = new(intent.Job, asset.Id, terminal, receipt);
            await state.WriteCompensationAsync(compensation, ct);
        }
        if (!compensation.ValidFor(intent) || compensation.Terminal != terminal ||
            await state.ReadAssetIdAsync(ct) != compensation.AssetId) throw Conflict();
        var current = await catalog.GetAsync(intent.Scope, compensation.AssetId, ct) ?? throw Conflict();
        var retired = current.OwnerScope == intent.Scope && current.Provider == "marb-import" &&
            current.Kind == compensation.Receipt.Kind && current.State == terminal &&
            current.LogicalSizeBytes == 0 && current.ContentHash is null;
        if (!Pending(current, intent, compensation.Receipt) && !retired) throw Conflict();
        if (retired && compensation.DeletionObservedAt is null) throw Conflict();

        if (compensation.DeletionObservedAt is null)
        {
            await state.DeleteCommittedForCompensationAsync(compensation, ct);
            // Persist the stable observation before changing the quota ledger.
            // If process termination interrupts deletion, the prior intent
            // proves which generated files were eligible for cleanup.
            compensation = compensation with { DeletionObservedAt = DateTimeOffset.UtcNow };
            await state.WriteCompensationAsync(compensation, ct);
        }
        if (state.HasCommitted || state.HasFinal || state.HasSealed) throw Conflict();
        await guard.RecordDeletionAsync(intent.Scope, compensation.Receipt.Bytes,
            "import-delete-" + intent.Job.ToString("N"), compensation.DeletionObservedAt!.Value, ct);
        if (!retired)
            await catalog.UpdateAsync(intent.Scope, current.Id, current.Version, 0, terminal, null, ct);
        state.DeleteStage();
        state.MarkReconciled();
    }
    private static bool Pending(Asset asset, ImportIntent intent, ImportWorker.Receipt receipt) =>
        asset.OwnerScope == intent.Scope && asset.Provider == "marb-import" && asset.State == "pending" &&
        asset.Kind == receipt.Kind && asset.LogicalSizeBytes == receipt.Bytes && asset.ContentHash == receipt.Sha256;
    private static MarbException Conflict() =>
        new(409, "import_compensation_conflict", "Import compensation requires explicit reconciliation.");
}
