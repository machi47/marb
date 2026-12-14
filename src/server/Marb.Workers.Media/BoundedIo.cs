using System.Security.Cryptography;

namespace Marb.Workers.Media;

public static class BoundedIo
{
    public static async Task<long> CopyAsync(Stream input, Stream output, long maxBytes,
        CancellationToken ct)
    {
        if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        var buffer = new byte[128 * 1024];
        long total = 0;
        while (true)
        {
            int n = await input.ReadAsync(buffer.AsMemory(), ct);
            if (n == 0) return total;
            if (n > maxBytes - total) throw new CompressionFailure("byte_limit_exceeded");
            await output.WriteAsync(buffer.AsMemory(0, n), ct);
            total += n;
        }
    }

    public static async Task<string> HashAsync(Stream input, CancellationToken ct) =>
        Convert.ToHexString(await SHA256.HashDataAsync(input, ct)).ToLowerInvariant();

    public static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var f = OpenRead(path);
        return await HashAsync(f, ct);
    }

    public static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

    public static FileStream Create(string path) => new(path, FileMode.CreateNew, FileAccess.Write,
        FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

    public static bool IsSha256(string? s) => s is { Length: 64 } && s.All(Uri.IsHexDigit);
    public static bool SameHash(string left, string right) =>
        IsSha256(left) && IsSha256(right) &&
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(left), Convert.FromHexString(right));

    // Hash-only restoration avoids writing a second full-size temporary file.
    public static async Task<(long Bytes, string Sha256)> HashBoundedAsync(Stream input, long max,
        CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[128 * 1024];
        long total = 0;
        while (true)
        {
            int n = await input.ReadAsync(buffer.AsMemory(), ct);
            if (n == 0) break;
            if (n > max - total) throw new CompressionFailure("byte_limit_exceeded");
            hash.AppendData(buffer, 0, n);
            total += n;
        }
        return (total, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
    }
}

// Non-owning stream wrapper; both sync and async writers enforce the same byte budget.
// One writer only; the compression streams are intentionally not concurrent.
internal sealed class LimitedWriter(Stream inner, long limit) : Stream
{
    private long written;
    private void Check(int count)
    {
        if (count > limit - written) throw new CompressionFailure("byte_limit_exceeded");
    }
    public override void Write(byte[] buffer, int offset, int count)
    {
        Check(count); inner.Write(buffer, offset, count); written += count;
    }
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Check(buffer.Length); inner.Write(buffer); written += buffer.Length;
    }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        Check(buffer.Length); await inner.WriteAsync(buffer, ct); written += buffer.Length;
    }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => written;
    public override long Position { get => written; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
