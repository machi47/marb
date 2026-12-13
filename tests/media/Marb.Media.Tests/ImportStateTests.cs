using System.Security.Cryptography;
using System.Text.Json;
using Marb.Contracts;
using Marb.Modules.Imports;
using Xunit;

namespace Marb.Media.Tests;

public sealed class ImportStateTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("marb-import-state-").FullName;
    private readonly ImportIntent intent = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        Guid.NewGuid(), 1024, null);
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SealChargePublishAndReopenAreDistinctDurableTransitions()
    {
        var payload = "synthetic-not-a-real-video"u8.ToArray();
        var digest = Convert.ToHexStringLower(SHA256.HashData(payload));
        Guid asset = Guid.NewGuid();
        await using (var state = await ImportState.OpenAsync(root, intent, Ct))
        {
            var stage = state.PrepareStage();
            await File.WriteAllBytesAsync(Path.Combine(stage, "media.mp4"), payload, Ct);
            await File.WriteAllTextAsync(Path.Combine(stage, "receipt.json"),
                JsonSerializer.Serialize(new ImportWorker.Receipt(payload.Length, digest, ".mp4", "video")), Ct);
            state.Seal();
            Assert.True(state.HasSealed);
            Assert.False(state.HasFinal);
            Assert.False(state.ChargeStarted);
            Assert.Throws<MarbException>(state.CommitOutput);
            state.MarkChargeStarted();
            Assert.Throws<MarbException>(state.DeleteUnchargedOutput);
            Assert.Equal(digest, (await ImportWorker.VerifyAsync(state.Sealed, intent.MaxBytes, digest, Ct)).Sha256);
        }
        // Simulates process restart after an ambiguous quota commit: exact same sealed
        // bytes are available, and an ordinary cleanup cannot discard them.
        await using (var recovered = await ImportState.OpenAsync(root, intent, Ct))
        {
            Assert.True(recovered.ChargeStarted);
            Assert.True(recovered.HasSealed);
            recovered.CommitOutput();
            Assert.True(recovered.HasCommitted);
            Assert.False(recovered.HasFinal);
            Assert.False(recovered.HasSealed);
            Assert.Throws<MarbException>(recovered.DeleteUnchargedOutput);
            // Only the caller observing a succeeded queue state may expose.
            recovered.ExposeSucceededOutput();
            Assert.True(recovered.HasFinal);
            Assert.False(recovered.HasCommitted);
            await recovered.WriteAssetIdAsync(asset, Ct);
            Assert.Equal(asset, await recovered.ReadAssetIdAsync(Ct));
            Assert.Equal(digest, (await ImportWorker.VerifyAsync(recovered.Final, intent.MaxBytes, digest, Ct)).Sha256);
            recovered.MarkReconciled();
        }
        await using var final = await ImportState.OpenAsync(root, intent, Ct);
        Assert.True(final.Reconciled);
        Assert.True(final.HasFinal);
        Assert.Equal(intent, await ImportState.ReadAsync(Assert.Single(ImportState.EnumerateIntents(root)), Ct));
    }

    [Fact]
    public async Task UnchargedCancellationDeletesOnlyWorkerGeneratedFiles()
    {
        await using var state = await ImportState.OpenAsync(root, intent, Ct);
        var stage = state.PrepareStage();
        await File.WriteAllBytesAsync(Path.Combine(stage, "payload.tmp"), [1,2,3], Ct);
        var foreign = Path.Combine(stage, "user-data.txt");
        await File.WriteAllTextAsync(foreign, "do not delete", Ct);
        Assert.Throws<MarbException>(state.DeleteUnchargedOutput);
        Assert.True(File.Exists(foreign));
        Assert.True(File.Exists(Path.Combine(stage, "payload.tmp")));
        File.Delete(foreign);
        state.DeleteUnchargedOutput();
        Assert.False(Directory.Exists(stage));
        Assert.False(state.HasFinal);
        Assert.False(state.ChargeStarted);
    }

    [Fact]
    public async Task PerJobLockAndIntentIdentityPreventConcurrentPublication()
    {
        await using (var state = await ImportState.OpenAsync(root, intent, Ct))
        {
            await Assert.ThrowsAsync<IOException>(() => ImportState.OpenAsync(root, intent, Ct));
        }
        await Assert.ThrowsAsync<MarbException>(() => ImportState.OpenAsync(root,
            intent with { Reservation = Guid.NewGuid() }, Ct));
        await using var other = await ImportState.OpenAsync(root, intent, Ct);
        Assert.False(other.ChargeStarted);
    }

    [Fact]
    public async Task CorruptedOrUnexpectedReceiptCannotBeRecovered()
    {
        await using var state = await ImportState.OpenAsync(root, intent, Ct);
        var stage = state.PrepareStage();
        var payload = new byte[32];
        var file = Path.Combine(stage, "media.mp4");
        await File.WriteAllBytesAsync(file, payload, Ct);
        await File.WriteAllTextAsync(Path.Combine(stage, "receipt.json"),
            JsonSerializer.Serialize(new ImportWorker.Receipt(payload.Length,
                Convert.ToHexStringLower(SHA256.HashData(payload)), ".mp4", "video")), Ct);
        state.Seal();
        await File.WriteAllBytesAsync(Path.Combine(state.Sealed, "media.mp4"), Enumerable.Repeat((byte)1, 32).ToArray(), Ct);
        await Assert.ThrowsAsync<IOException>(() => ImportWorker.VerifyAsync(state.Sealed, 1024, null, Ct));
        Assert.False(state.ChargeStarted);
        state.DeleteUnchargedOutput();
    }

    [Fact]
    public async Task SymlinkedStageIsNeverTraversedOnUnix()
    {
        if (OperatingSystem.IsWindows()) return; // Windows symlink creation needs privilege.
        await using var state = await ImportState.OpenAsync(root, intent, Ct);
        var target = Directory.CreateDirectory(Path.Combine(root, "outside"));
        var protectedFile = Path.Combine(target.FullName, "payload.tmp");
        await File.WriteAllTextAsync(protectedFile, "fixture", Ct);
        Directory.CreateSymbolicLink(state.Stage, target.FullName);
        Assert.Throws<MarbException>(state.DeleteUnchargedOutput);
        Assert.Equal("fixture", await File.ReadAllTextAsync(protectedFile, Ct));
        Directory.Delete(state.Stage);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
