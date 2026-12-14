using System.Security.Cryptography;
using Marb.Workers.Media;
using Xunit;

namespace Marb.Compression.Engine.Tests;

public sealed class EngineTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("marb-compression-test-").FullName;
    private readonly ProcessingLimits limits = new(MaxInputBytes: 4 * 1024 * 1024,
        MaxOutputBytes: 4 * 1024 * 1024, TimeoutSeconds: 30);
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OriginalInfo Info(byte[] data, bool paired = false) =>
        new(data.LongLength, Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(),
            SourceFormat.Other, new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero), paired);

    private string Work() => Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public async Task ByteExactArchiveRestoresEveryByteAndLeavesOriginalUnchanged()
    {
        byte[] original = Enumerable.Range(0, 1024 * 1024).Select(i => (byte)(i % 23)).ToArray();
        var info = Info(original);
        string work = Work();
        await using var source = new MemoryStream(original, writable: false);
        var result = await new CompressionEngine(limits).PrepareAsync(source, info,
            new(CompressionMode.ReversibleArchive, original.Length), work, Ct);
        Assert.True(result.Receipt.ExactByteRestorationVerified);
        Assert.False(result.Receipt.ExactPixelsVerified);
        Assert.Equal(info.Sha256, result.Receipt.InputSha256);
        Assert.True(result.Receipt.OutputBytes < original.LongLength);
        Assert.Single(Directory.EnumerateFileSystemEntries(work));
        string restored = Path.Combine(root, "restored.bin");
        await ByteArchive.RestoreAsync(result.Path, restored, result.Receipt, limits, Ct);
        Assert.Equal(original, await File.ReadAllBytesAsync(restored, Ct));
        Assert.Equal(info.Sha256, await BoundedIo.HashFileAsync(restored, Ct));
        Assert.Equal(info.ModifiedUtc.UtcDateTime, File.GetLastWriteTimeUtc(restored));
        Assert.Equal(info.Sha256, Convert.ToHexString(SHA256.HashData(original)).ToLowerInvariant());
    }

    [Fact]
    public async Task CorruptArchiveCannotRestoreOrOverwrite()
    {
        byte[] data = new byte[100_000];
        await using var source = new MemoryStream(data);
        var result = await new CompressionEngine(limits).PrepareAsync(source, Info(data),
            new(CompressionMode.ReversibleArchive, 100_000), Work(), Ct);
        var encoded = await File.ReadAllBytesAsync(result.Path, Ct);
        encoded[0] ^= 0x01;
        await File.WriteAllBytesAsync(result.Path, encoded, Ct);
        string restored = Path.Combine(root, "restore.bin");
        var error = await Assert.ThrowsAsync<CompressionFailure>(() =>
            ByteArchive.RestoreAsync(result.Path, restored, result.Receipt, limits, Ct));
        Assert.Equal("archive_validation_failed", error.Code);
        Assert.False(File.Exists(restored));
    }

    [Fact]
    public async Task IncompressibleInputDoesNotClaimSavings()
    {
        byte[] data = new byte[128 * 1024];
        new Random(19).NextBytes(data);
        await using var source = new MemoryStream(data);
        var error = await Assert.ThrowsAsync<CompressionFailure>(() => new CompressionEngine(limits)
            .PrepareAsync(source, Info(data), new(CompressionMode.ReversibleArchive, data.Length), Work(), Ct));
        Assert.Equal("no_savings", error.Code);
    }

    [Fact]
    public async Task HardOutputCapCannotBeExceededEvenOnFailure()
    {
        byte[] data = new byte[100_000];
        string work = Work();
        await using var source = new MemoryStream(data);
        var error = await Assert.ThrowsAsync<CompressionFailure>(() => new CompressionEngine(limits)
            .PrepareAsync(source, Info(data), new(CompressionMode.ReversibleArchive, 1), work, Ct));
        Assert.Equal("byte_limit_exceeded", error.Code);
        string output = Path.Combine(work, "derivative.br");
        if (File.Exists(output)) Assert.True(new FileInfo(output).Length <= 1);
    }

    [Fact]
    public async Task SourceIntegrityMismatchAndCancellationProduceNoPreparedArtifact()
    {
        byte[] data = new byte[4096];
        var invalid = Info(data) with { Sha256 = new string('a', 64) };
        await using var source = new MemoryStream(data);
        string work = Work();
        var error = await Assert.ThrowsAsync<CompressionFailure>(() => new CompressionEngine(limits)
            .PrepareAsync(source, invalid, new(CompressionMode.ReversibleArchive, 4096), work, Ct));
        Assert.Equal("source_changed", error.Code);
        Assert.False(File.Exists(Path.Combine(work, "derivative.br")));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await using var interrupted = new MemoryStream(data);
        string interruptedWork = Work();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new CompressionEngine(limits)
            .PrepareAsync(interrupted, Info(data), new(CompressionMode.ReversibleArchive, 4096),
                interruptedWork, cancelled.Token));
        Assert.False(File.Exists(Path.Combine(interruptedWork, "derivative.br")));
    }

    [Fact]
    public async Task PairedAssetCannotBeSilentlyTransformed()
    {
        byte[] data = new byte[100];
        await using var source = new MemoryStream(data);
        var error = await Assert.ThrowsAsync<CompressionFailure>(() => new CompressionEngine(limits)
            .PrepareAsync(source, Info(data, paired: true), new(CompressionMode.PixelLossless, 100), Work(), Ct));
        Assert.Equal("paired_asset_requires_original", error.Code);
    }

    [Fact]
    public void ExplicitPoliciesRejectReplacementAndInvalidGeometry()
    {
        Assert.Throws<CompressionFailure>(() => new CompressionSpec(CompressionMode.ReversibleArchive, 100,
            ReplaceOriginal: true).Validate(limits));
        Assert.Throws<CompressionFailure>(() => new CompressionSpec(CompressionMode.VideoQuality, 100,
            Crf: 15).Validate(limits));
        Assert.Throws<CompressionFailure>(() => new CompressionSpec(CompressionMode.VideoDownscale, 100,
            Crf: 23, Width: 321, Height: 240).Validate(limits));
        Assert.Throws<CompressionFailure>(() => new CompressionSpec(CompressionMode.VideoQuality, 100,
            Crf: 23, PreferHardware: true).Validate(limits));
        new CompressionSpec(CompressionMode.VideoBitrate, 100, BitrateKbps: 512,
            PreferHardware: true).Validate(limits);
        new CompressionSpec(CompressionMode.PreserveOriginal).Validate(limits);
    }

    [Fact]
    public async Task BoundedCopyNeverWritesBeyondReservation()
    {
        await using var source = new MemoryStream(new byte[4096]);
        await using var destination = new MemoryStream();
        var error = await Assert.ThrowsAsync<CompressionFailure>(() =>
            BoundedIo.CopyAsync(source, destination, 32, Ct));
        Assert.Equal("byte_limit_exceeded", error.Code);
        Assert.True(destination.Length <= 32);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
