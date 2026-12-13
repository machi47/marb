using System.Security.Cryptography;
using System.Text.Json;
using Marb.Contracts;
using Marb.Modules.Imports;
using Xunit;

namespace Marb.Media.Tests;

public sealed class CompensationTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("marb-compensation-").FullName;
    private readonly ImportIntent intent = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1024, null);
    private static readonly byte[] Bytes = [1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16];
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private Job Terminal(JobState state = JobState.Cancelled) => new(intent.Job, ImportModule.JobType,
        intent.Scope, state, 1, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, state == JobState.Cancelled);

    private async Task<ImportState> PrepareAsync(bool committed)
    {
        var state = await ImportState.OpenAsync(root, intent, Ct);
        try
        {
            var path = state.PrepareStage();
            await File.WriteAllBytesAsync(Path.Combine(path, "media.mp4"), Bytes, Ct);
            var receipt = new ImportWorker.Receipt(Bytes.Length, Convert.ToHexStringLower(SHA256.HashData(Bytes)), ".mp4", "video");
            await File.WriteAllTextAsync(Path.Combine(path, "receipt.json"), JsonSerializer.Serialize(receipt), Ct);
            state.Seal(); state.MarkChargeStarted();
            if (committed) state.CommitOutput();
            return state;
        }
        catch { await state.DisposeAsync(); throw; }
    }

    [Fact]
    public async Task LostCompensationReplyReplaysExactObservationWithoutDoubleRefund()
    {
        var adapters = new Adapters(intent) { LoseDeletionReply = true };
        await using (var state = await PrepareAsync(true))
        {
            await Assert.ThrowsAsync<IOException>(() => ImportCompensation.ReconcileAsync(state, Terminal(), adapters, adapters, adapters, Ct));
            Assert.False(state.HasCommitted);
            Assert.False(state.HasFinal);
            Assert.False(state.Reconciled);
            Assert.NotNull((await state.ReadCompensationAsync(Ct))!.DeletionObservedAt);
            Assert.Equal(1, adapters.Refunds);
            Assert.Equal("pending", adapters.StoredAsset!.State);
        }
        await using var recovered = await ImportState.OpenAsync(root, intent, Ct);
        await ImportCompensation.ReconcileAsync(recovered, Terminal(), adapters, adapters, adapters, Ct);
        Assert.True(recovered.Reconciled);
        Assert.Equal(1, adapters.Refunds);
        Assert.Equal(2, adapters.DeletionCalls);
        Assert.Equal(1, adapters.CommitCalls);
        Assert.Equal("cancelled", adapters.StoredAsset!.State);
        Assert.Equal(0, adapters.StoredAsset.LogicalSizeBytes);
    }

    [Fact]
    public async Task AmbiguousSealedChargeAndVisibleSuccessAreNeverDeleted()
    {
        var adapters = new Adapters(intent);
        await using var state = await PrepareAsync(false);
        await ImportCompensation.ReconcileAsync(state, Terminal(), adapters, adapters, adapters, Ct);
        Assert.True(state.HasSealed);
        Assert.Equal(0, adapters.Refunds);
        state.CommitOutput(); state.ExposeSucceededOutput();
        await ImportCompensation.ReconcileAsync(state, Terminal(), adapters, adapters, adapters, Ct);
        Assert.True(state.HasFinal);
        Assert.Equal(0, adapters.CommitCalls);
        Assert.Equal(0, adapters.Refunds);
    }

    [Fact]
    public async Task ForeignFileBlocksCompensationBeforeRefund()
    {
        var adapters = new Adapters(intent);
        await using var state = await PrepareAsync(true);
        var foreign = Path.Combine(state.Committed, "foreign.txt");
        await File.WriteAllTextAsync(foreign, "fixture", Ct);
        await Assert.ThrowsAsync<MarbException>(() => ImportCompensation.ReconcileAsync(state, Terminal(), adapters, adapters, adapters, Ct));
        Assert.True(File.Exists(foreign));
        Assert.True(state.HasCommitted);
        Assert.Equal(0, adapters.Refunds);
    }

    private sealed class Adapters(ImportIntent intent) : IQuotaReservations, IImportReservationGuard, IAssetCatalog
    {
        public bool IsConfigured => true;
        public bool LoseDeletionReply;
        public int CommitCalls, DeletionCalls, Refunds;
        public Asset? StoredAsset;
        private (string Key, long Bytes, DateTimeOffset Observed)? deletion;
        public Task<Reservation> CommitAsync(OwnerScope scope, Guid id, long actual, CancellationToken ct)
        {
            Assert.Equal(intent.Scope, scope); Assert.Equal(intent.Reservation, id); Assert.Equal(Bytes.Length, actual);
            CommitCalls++;
            return Task.FromResult(new Reservation(id, scope, intent.MaxBytes, StorageClass.Original,
                DateTimeOffset.UtcNow.AddHours(1), ReservationState.Committed, "fixture"));
        }
        public Task RecordDeletionAsync(OwnerScope scope, long bytes, string key, DateTimeOffset observed, CancellationToken ct)
        {
            Assert.Equal(intent.Scope, scope); Assert.Equal(Bytes.Length, bytes);
            DeletionCalls++;
            if (deletion is null) { deletion = (key, bytes, observed); Refunds++; }
            else Assert.Equal(deletion.Value, (key, bytes, observed));
            if (LoseDeletionReply) { LoseDeletionReply = false; throw new IOException("synthetic lost reply"); }
            return Task.CompletedTask;
        }
        public Task<Asset> RegisterAsync(AssetRegistration r, CancellationToken ct)
        {
            StoredAsset ??= new(Guid.NewGuid(), r.OwnerScope, r.Kind, r.Provider, r.LogicalSizeBytes, r.State,
                r.ContentHash, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1);
            return Task.FromResult(StoredAsset);
        }
        public Task<Asset?> GetAsync(OwnerScope scope, Guid id, CancellationToken ct) =>
            Task.FromResult(StoredAsset?.Id == id && StoredAsset.OwnerScope == scope ? StoredAsset : null);
        public Task<Asset> UpdateAsync(OwnerScope scope, Guid id, long version, long bytes, string state, string? hash, CancellationToken ct)
        {
            Assert.Equal(StoredAsset!.Id, id); Assert.Equal(StoredAsset.Version, version);
            StoredAsset = StoredAsset with { LogicalSizeBytes = bytes, State = state, ContentHash = hash, Version = version+1 };
            return Task.FromResult(StoredAsset);
        }
        public Task<Reservation> ReserveAsync(ReservationRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<Reservation> ReleaseAsync(OwnerScope scope, Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<Reservation> EnsurePendingAsync(OwnerScope scope, Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<StorageUsage> GetUsageAsync(OwnerScope scope, CancellationToken ct) => throw new NotSupportedException();
        public Task<Page<Asset>> ListAsync(OwnerScope scope, string? cursor, int limit, CancellationToken ct) => throw new NotSupportedException();
        Task<CatalogUsage> IAssetCatalog.GetUsageAsync(OwnerScope scope, CancellationToken ct) => throw new NotSupportedException();
    }
    public void Dispose() => Directory.Delete(root, recursive: true);
}
