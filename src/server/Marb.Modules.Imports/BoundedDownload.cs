using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using Marb.Contracts;

namespace Marb.Modules.Imports;

public sealed record DownloadedMedia(long Bytes, string Sha256, string Extension, string Kind);

public sealed class BoundedDownload
{
    // Production creates the checked transport; an explicit handler parameter is only
    // used by the synthetic tests to exercise response/redirect handling.
    public async Task<DownloadedMedia> DownloadAsync(Uri uri, string temporaryPath, long maxBytes,
        string? expectedSha256, bool allowHttp, Func<long, CancellationToken, Task> onBytes,
        CancellationToken ct, HttpClient? testClient = null)
    {
        if (maxBytes < 16) throw new MarbException(400, "invalid_size", "Invalid import size.");
        uri = PublicNetwork.Parse(uri.AbsoluteUri, allowHttp);
        using var ownedClient = testClient is null ? PublicNetwork.CreateClient() : null;
        var client = testClient ?? ownedClient!;
        for (int redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            using var headersDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headersDeadline.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headersDeadline.Token);
            headersDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (redirects >= 5) throw new MarbException(400, "import_redirect_limit", "Too many redirects.");
                uri = PublicNetwork.Redirect(uri, response.Headers.Location, allowHttp);
                continue;
            }
            if (response.StatusCode != HttpStatusCode.OK)
                throw new MarbException(502, "import_origin_status", "The origin did not return a complete download.");
            if (response.Content.Headers.ContentEncoding.Any(x => !x.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                throw new MarbException(415, "import_encoding", "Encoded transfer bodies are not supported.");
            var declared = response.Content.Headers.ContentLength;
            if (declared > maxBytes) throw TooLarge();
            var mime = response.Content.Headers.ContentType?.MediaType;
            if (mime is not null && !mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) &&
                !mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) &&
                !mime.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase) &&
                !mime.Equals("application/ogg", StringComparison.OrdinalIgnoreCase))
                throw new MarbException(415, "import_media_type", "The origin did not return supported media.");
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var target = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            byte[] prefix = new byte[64]; int prefixLength = 0; long total = 0;
            try
            {
                while (true)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    idle.CancelAfter(TimeSpan.FromSeconds(30));
                    var n = await source.ReadAsync(buffer.AsMemory(0, 128 * 1024), idle.Token);
                    if (n == 0) break;
                    if (n > maxBytes - total) throw TooLarge();
                    var copy = Math.Min(n, prefix.Length - prefixLength);
                    if (copy > 0) { Array.Copy(buffer, 0, prefix, prefixLength, copy); prefixLength += copy; }
                    hash.AppendData(buffer, 0, n);
                    await target.WriteAsync(buffer.AsMemory(0, n), ct);
                    total += n;
                    await onBytes(total, ct);
                }
                if (declared.HasValue && declared.Value != total)
                    throw new MarbException(502, "import_truncated", "The origin returned an incomplete file.");
                var (extension, kind) = Identify(prefix.AsSpan(0, prefixLength));
                var digest = Convert.ToHexStringLower(hash.GetHashAndReset());
                if (expectedSha256 is not null && !digest.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new MarbException(409, "import_hash_mismatch", "The download did not match its expected SHA-256.");
                await target.FlushAsync(ct);
                target.Flush(flushToDisk: true);
                return new(total, digest, extension, kind);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
    }

    // Container signature only, not a full codec decoder, malware scan or DRM detector.
    public static (string Extension, string Kind) Identify(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 12 && b.Slice(4, 4).SequenceEqual("ftyp"u8)) return (".mp4", "video");
        if (b.StartsWith(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 })) return (".mkv", "video");
        if (b.StartsWith("fLaC"u8)) return (".flac", "audio");
        if (b.StartsWith("ID3"u8) || (b.Length >= 4 && b[0] == 0xff && (b[1] & 0xe0) == 0xe0 &&
            (b[1] & 0x18) != 0x08 && (b[1] & 0x06) != 0 && (b[2] & 0xf0) is not (0 or 0xf0)))
            return (".mp3", "audio");
        if (b.Length >= 12 && b.StartsWith("RIFF"u8) && b.Slice(8, 4).SequenceEqual("WAVE"u8))
            return (".wav", "audio");
        if (b.StartsWith("OggS"u8)) return (".ogg", "audio");
        throw new MarbException(415, "import_unsupported_container", "The download has an unsupported container signature.");
    }

    private static MarbException TooLarge() =>
        new(413, "import_size_limit", "The download exceeded its reserved byte limit.");
}
