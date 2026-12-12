using System.IO.Compression;

namespace Marb.Workers.Media;

// The format is a single Brotli stream (RFC 7932). Its durable receipt carries the
// original length and SHA-256; the bytes alone are not sufficient for safe restoration.
public static class ByteArchive
{
    public static async Task EncodeAsync(string input, string output, long inputBytes, long cap,
        string expectedHash, CancellationToken ct)
    {
        if (inputBytes <= 1) throw new CompressionFailure("no_savings");
        // Require actual savings; already-compressed JPEG/HEIC and random files may fail.
        await using (var source = BoundedIo.OpenRead(input))
        await using (var destination = BoundedIo.Create(output))
        {
            var bounded = new LimitedWriter(destination, Math.Min(cap, inputBytes - 1));
            try
            {
                await using (var codec = new BrotliStream(bounded, CompressionLevel.Optimal, leaveOpen: true))
                    await BoundedIo.CopyAsync(source, codec, inputBytes, ct);
            }
            catch (CompressionFailure e) when (e.Code == "byte_limit_exceeded")
            {
                throw new CompressionFailure(cap < inputBytes - 1 ? "byte_limit_exceeded" : "no_savings");
            }
            await destination.FlushAsync(ct);
            destination.Flush(flushToDisk: true);
        }
        await using var archive = BoundedIo.OpenRead(output);
        await using var restored = new BrotliStream(archive, System.IO.Compression.CompressionMode.Decompress, leaveOpen: false);
        var checkedBytes = await BoundedIo.HashBoundedAsync(restored, inputBytes, ct);
        if (checkedBytes.Bytes != inputBytes || !BoundedIo.SameHash(checkedBytes.Sha256, expectedHash))
            throw new CompressionFailure("archive_validation_failed");
    }

    /// Destination is caller-owned PRIVATE staging, never the original or a public path.
    /// Caller must discard it on any exception and publish only after this method succeeds.
    public static async Task RestoreAsync(string archivePath, string stagingPath, ArtifactReceipt receipt,
        ProcessingLimits limits, CancellationToken ct)
    {
        limits.Validate();
        if (receipt.Mode != Marb.Workers.Media.CompressionMode.ReversibleArchive ||
            !receipt.ExactByteRestorationVerified || receipt.InputBytes <= 0 ||
            receipt.InputBytes > limits.MaxInputBytes || receipt.OutputBytes <= 0 ||
            receipt.OutputBytes > limits.MaxOutputBytes ||
            new FileInfo(archivePath).Length != receipt.OutputBytes ||
            !BoundedIo.SameHash(await BoundedIo.HashFileAsync(archivePath, ct), receipt.OutputSha256))
            throw new CompressionFailure("archive_validation_failed");
        bool created = false;
        try
        {
            await using (var archive = BoundedIo.OpenRead(archivePath))
            await using (var restored = new BrotliStream(archive, System.IO.Compression.CompressionMode.Decompress))
            await using (var output = BoundedIo.Create(stagingPath))
            {
                created = true;
                if (await BoundedIo.CopyAsync(restored, output, receipt.InputBytes, ct) != receipt.InputBytes)
                    throw new CompressionFailure("archive_validation_failed");
                await output.FlushAsync(ct);
                output.Flush(true);
            }
            if (!BoundedIo.SameHash(await BoundedIo.HashFileAsync(stagingPath, ct), receipt.InputSha256))
                throw new CompressionFailure("archive_validation_failed");
            File.SetLastWriteTimeUtc(stagingPath, receipt.OriginalModifiedUtc.UtcDateTime);
        }
        catch
        {
            if (created) File.Delete(stagingPath);
            throw;
        }
    }
}
