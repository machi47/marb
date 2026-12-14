using System.Diagnostics;

namespace Marb.Workers.Media;

public interface IMediaCodec
{
    Task<(string Codec, bool PixelExact)> EncodeAsync(string input, string output, OriginalInfo info,
        CompressionSpec spec, string workspace, CancellationToken ct);
}

/// The caller owns the workspace and reservation. On success only the validated derivative
/// remains; the source snapshot is removed. On failure the caller must clean the workspace.
public sealed class CompressionEngine(ProcessingLimits limits, IMediaCodec? media = null)
{
    public async Task<PreparedArtifact> PrepareAsync(Stream source, OriginalInfo original,
        CompressionSpec spec, string workspace, CancellationToken ct)
    {
        limits.Validate(); spec.Validate(limits);
        if (spec.Mode == CompressionMode.PreserveOriginal)
            throw new CompressionFailure("original_requires_no_job");
        if (original.Bytes <= 0 || original.Bytes > limits.MaxInputBytes ||
            !BoundedIo.IsSha256(original.Sha256) || !Enum.IsDefined(original.Format))
            throw new CompressionFailure("invalid_source");
        if (original.HasPairedAssets && spec.Mode != CompressionMode.ReversibleArchive)
            throw new CompressionFailure("paired_asset_requires_original");
        if (!Path.IsPathFullyQualified(workspace) || !Directory.Exists(workspace) ||
            Directory.EnumerateFileSystemEntries(workspace).Any())
            throw new CompressionFailure("invalid_workspace");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(limits.TimeoutSeconds));
        var token = deadline.Token;
        var watch = Stopwatch.StartNew();
        string input = Path.Combine(workspace, original.Format switch
        {
            SourceFormat.Ppm => "source.ppm", SourceFormat.Mp4 => "source.mp4",
            SourceFormat.Png => "source.png", _ => "source.bin"
        });
        string output = Path.Combine(workspace, spec.Mode switch
        {
            CompressionMode.ReversibleArchive => "derivative.br",
            CompressionMode.PixelLossless => "derivative.png", _ => "derivative.mp4"
        });
        try
        {
            await using (var snapshot = BoundedIo.Create(input))
            {
                if (await BoundedIo.CopyAsync(source, snapshot, original.Bytes, token) != original.Bytes)
                    throw new CompressionFailure("source_changed");
                await snapshot.FlushAsync(token);
            }
            if (!BoundedIo.SameHash(await BoundedIo.HashFileAsync(input, token), original.Sha256))
                throw new CompressionFailure("source_changed");
            string codec;
            bool byteExact = spec.Mode == CompressionMode.ReversibleArchive, pixelExact = false;
            if (byteExact)
            {
                await ByteArchive.EncodeAsync(input, output, original.Bytes, spec.MaxOutputBytes, original.Sha256, token);
                codec = "brotli-rfc7932";
            }
            else
            {
                if (media is null) throw new CompressionFailure("native_unavailable");
                (codec, pixelExact) = await media.EncodeAsync(input, output, original, spec, workspace, token);
            }
            long bytes = new FileInfo(output).Length;
            if (bytes <= 0 || bytes > spec.MaxOutputBytes)
                throw new CompressionFailure("byte_limit_exceeded");
            string hash = await BoundedIo.HashFileAsync(output, token);
            File.SetLastWriteTimeUtc(output, original.ModifiedUtc.UtcDateTime);
            File.Delete(input);
            token.ThrowIfCancellationRequested();
            return new(output, new(spec.Mode, codec, original.Bytes, original.Sha256.ToLowerInvariant(),
                bytes, hash, original.ModifiedUtc, watch.ElapsedMilliseconds, byteExact, pixelExact));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CompressionFailure("processing_timeout");
        }
    }
}
