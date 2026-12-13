using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Marb.Workers.Media;

public sealed record PngRepackResult(int Width, int Height, string FilteredScanlineSha256);

/// Lossless PNG container repacking using the framework zlib implementation. It
/// does not implement a pixel codec, change filters, interpret EXIF/ICC, or rewrite
/// metadata. The only replaced chunks are consecutive IDATs. NativeCodec separately
/// decodes and compares complete RGBA pixels before issuing an artifact receipt.
/// This narrow profile deliberately rejects unsupported or ambiguous PNG structures.
public static class PngLosslessRepacker
{
    public const int MaximumEncodedBytes = 32 * 1024 * 1024;
    private const int MaximumScanlineBytes = 64 * 1024 * 1024;
    private const int MaximumMetadataBytes = 4 * 1024 * 1024;
    private const int MaximumChunks = 4096;
    private const int IdatChunkBytes = 64 * 1024;
    private static readonly byte[] Signature = [137,80,78,71,13,10,26,10];
    private static readonly uint[] CrcTable = MakeCrcTable();
    private static readonly HashSet<string> KnownMetadata = new(StringComparer.Ordinal)
    {
        "cHRM","gAMA","iCCP","sBIT","sRGB","pHYs","tIME","tEXt","zTXt","iTXt","eXIf","bKGD","tRNS","sPLT"
    };
    private static readonly HashSet<string> Repeatable = new(StringComparer.Ordinal)
    { "tEXt","zTXt","iTXt","sPLT" };
    private static readonly HashSet<string> BeforeIdat = new(StringComparer.Ordinal)
    { "cHRM","gAMA","iCCP","sBIT","sRGB","pHYs","eXIf","bKGD","tRNS","sPLT" };
    private sealed record Chunk(string Type, int Start, int Total);
    private sealed record Parsed(int Width, int Height, int Channels, List<Chunk> Chunks, byte[] Idat);

    public static async Task<PngRepackResult> RepackAsync(string source, string output,
        long maxOutputBytes, ProcessingLimits limits, CancellationToken ct)
    {
        limits.Validate();
        if (maxOutputBytes <= 0 || maxOutputBytes > limits.MaxOutputBytes)
            throw new CompressionFailure("invalid_output_limit");
        await using var input = BoundedIo.OpenRead(source);
        if (input.Length < 57 || input.Length > Math.Min(limits.MaxInputBytes, MaximumEncodedBytes))
            throw new CompressionFailure("png_size_unsupported");
        var original = new byte[(int)input.Length];
        await input.ReadExactlyAsync(original, ct);
        if (input.ReadByte() != -1) throw new CompressionFailure("source_changed");
        var parsed = Parse(original, limits, ct);
        long cap = Math.Min(maxOutputBytes, original.LongLength - 1);
        try
        {
            using var encoded = new MemoryStream();
            string scanlineHash;
            // Keep memory bounded and avoid additional unaccounted disk files.
            await using (var compressor = new ZLibStream(new LimitedWriter(encoded, cap),
                CompressionLevel.SmallestSize, leaveOpen: true))
                scanlineHash = await ReadScanlinesAsync(parsed, compressor, ct);

            byte[] compressed = encoded.ToArray();
            string roundTrip = await ReadScanlinesAsync(parsed with { Idat = compressed }, Stream.Null, ct);
            if (!BoundedIo.SameHash(scanlineHash, roundTrip))
                throw new CompressionFailure("pixel_validation_failed");

            bool created = false;
            try
            {
                await using (var target = BoundedIo.Create(output))
                {
                    created = true;
                    var limited = new LimitedWriter(target, cap);
                    await limited.WriteAsync(Signature, ct);
                    bool written = false;
                    foreach (var chunk in parsed.Chunks)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (chunk.Type != "IDAT")
                        {
                            await limited.WriteAsync(original.AsMemory(chunk.Start, chunk.Total), ct);
                            continue;
                        }
                        if (written) continue;
                        written = true;
                        for (int offset = 0; offset < compressed.Length; offset += IdatChunkBytes)
                        {
                            int count = Math.Min(IdatChunkBytes, compressed.Length - offset);
                            byte[] frame = new byte[count + 12];
                            BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)count);
                            "IDAT"u8.CopyTo(frame.AsSpan(4));
                            compressed.AsSpan(offset, count).CopyTo(frame.AsSpan(8));
                            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(count + 8),
                                Crc(frame.AsSpan(4, count + 4)));
                            await limited.WriteAsync(frame, ct);
                        }
                    }
                    await target.FlushAsync(ct);
                    target.Flush(true);
                    if (target.Length >= original.Length || target.Length > maxOutputBytes)
                        throw new CompressionFailure("no_savings");
                }
                // Reparse the actual persisted output, not merely the in-memory deflate
                // buffer. Verify every non-IDAT chunk, CRC, geometry and scanline byte.
                await using var check = BoundedIo.OpenRead(output);
                if (check.Length > cap) throw new CompressionFailure("byte_limit_exceeded");
                var actual = new byte[(int)check.Length];
                await check.ReadExactlyAsync(actual, ct);
                var after = Parse(actual, limits, ct);
                var beforeMeta = parsed.Chunks.Where(x => x.Type != "IDAT").ToArray();
                var afterMeta = after.Chunks.Where(x => x.Type != "IDAT").ToArray();
                if (after.Width != parsed.Width || after.Height != parsed.Height ||
                    after.Channels != parsed.Channels || beforeMeta.Length != afterMeta.Length)
                    throw new CompressionFailure("metadata_changed");
                for (int i = 0; i < beforeMeta.Length; i++)
                {
                    var a = beforeMeta[i]; var b = afterMeta[i];
                    if (a.Type != b.Type || a.Total != b.Total ||
                        !original.AsSpan(a.Start,a.Total).SequenceEqual(actual.AsSpan(b.Start,b.Total)))
                        throw new CompressionFailure("metadata_changed");
                }
                string actualHash = await ReadScanlinesAsync(after, Stream.Null, ct);
                if (!BoundedIo.SameHash(scanlineHash, actualHash))
                    throw new CompressionFailure("pixel_validation_failed");
                return new(parsed.Width, parsed.Height, scanlineHash);
            }
            catch
            {
                if (created) File.Delete(output);
                throw;
            }
        }
        catch (CompressionFailure e) when (e.Code == "byte_limit_exceeded" && cap == original.LongLength - 1)
        { throw new CompressionFailure("no_savings"); }
    }

    private static Parsed Parse(byte[] data, ProcessingLimits limits, CancellationToken ct)
    {
        if (!data.AsSpan().StartsWith(Signature)) throw Invalid();
        int cursor = Signature.Length, width = 0, height = 0, channels = 0, metadata = 0;
        bool idat = false, afterIdat = false, ended = false;
        var chunks = new List<Chunk>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using var idatData = new MemoryStream();
        while (cursor < data.Length)
        {
            ct.ThrowIfCancellationRequested();
            if (chunks.Count >= MaximumChunks || data.Length - cursor < 12 || ended) throw Invalid();
            uint length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(cursor, 4));
            if (length > (uint)(data.Length - cursor - 12)) throw Invalid();
            int n = (int)length;
            var typeBytes = data.AsSpan(cursor + 4, 4);
            foreach (byte b in typeBytes)
                if (b is not (>= 65 and <= 90) and not (>= 97 and <= 122)) throw Invalid();
            if (typeBytes[2] >= 97) throw Invalid(); // reserved bit
            string type = Encoding.ASCII.GetString(typeBytes);
            if (BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(cursor + 8 + n,4)) !=
                Crc(data.AsSpan(cursor+4,n+4))) throw Invalid();
            var payload = data.AsSpan(cursor+8,n);
            if (chunks.Count == 0 && type != "IHDR") throw Invalid();
            if (type == "IHDR")
            {
                if (chunks.Count != 0 || n != 13) throw Invalid();
                uint w = BinaryPrimitives.ReadUInt32BigEndian(payload), h = BinaryPrimitives.ReadUInt32BigEndian(payload[4..]);
                if (w is 0 or > 16384 || h is 0 or > 16384 || (long)w*h > limits.MaxPixels ||
                    payload[8] != 8 || payload[10] != 0 || payload[11] != 0 || payload[12] != 0)
                    throw Unsupported();
                channels = payload[9] switch { 0 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
                if (channels == 0 || ((long)w*channels+1)*h > MaximumScanlineBytes)
                    throw Unsupported();
                width = (int)w; height = (int)h;
            }
            else if (type == "IDAT")
            {
                if (afterIdat) throw Invalid();
                idat = true;
                idatData.Write(payload);
            }
            else if (type == "IEND")
            {
                if (n != 0 || !idat || cursor + n + 12 != data.Length) throw Invalid();
                ended = true;
            }
            else
            {
                if (idat) afterIdat = true;
                // Never silently drop animation, palette, or unfamiliar critical/
                // unsafe-to-copy chunks. Unknown safe ancillary chunks stay verbatim.
                if (type is "acTL" or "fcTL" or "fdAT" or "PLTE" or "hIST" ||
                    (!KnownMetadata.Contains(type) && !(typeBytes[0] >= 97 && typeBytes[3] >= 97)))
                    throw Unsupported();
                if (BeforeIdat.Contains(type) && idat) throw Invalid();
                if (KnownMetadata.Contains(type) && !Repeatable.Contains(type) && !seen.Add(type)) throw Invalid();
                if (type == "tRNS" && (channels == 1 ? n != 2 : channels == 3 ? n != 6 : true)) throw Invalid();
                metadata = checked(metadata+n+12);
                if (metadata > MaximumMetadataBytes) throw Unsupported();
            }
            chunks.Add(new(type,cursor,n+12));
            cursor += n + 12;
        }
        if (!ended || width == 0 || idatData.Length < 6) throw Invalid();
        return new(width,height,channels,chunks,idatData.ToArray());
    }

    private static async Task<string> ReadScanlinesAsync(Parsed image, Stream output, CancellationToken ct)
    {
        byte[] compressed = image.Idat;
        if (compressed.Length < 6 || (compressed[0] & 15) != 8 || (compressed[0] >> 4) > 7 ||
            ((compressed[0] << 8) | compressed[1]) % 31 != 0 || (compressed[1] & 32) != 0)
            throw Invalid();
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var memory = new MemoryStream(compressed,false);
        await using var zlib = new ZLibStream(memory,System.IO.Compression.CompressionMode.Decompress);
        byte[] row = new byte[checked(image.Width*image.Channels+1)];
        uint a=1,b=0;
        try
        {
            for (int y=0;y<image.Height;y++)
            {
                ct.ThrowIfCancellationRequested();
                await zlib.ReadExactlyAsync(row,ct);
                if (row[0] > 4) throw Invalid();
                digest.AppendData(row);
                // Check the RFC 1950 trailer independently; no silent truncated
                // decompression accepted even if a runtime returns EOF.
                foreach (byte value in row) { a=(a+value)%65521; b=(b+a)%65521; }
                await output.WriteAsync(row,ct);
            }
            if (await zlib.ReadAsync(new byte[1],ct) != 0 ||
                BinaryPrimitives.ReadUInt32BigEndian(compressed.AsSpan(compressed.Length-4)) != ((b<<16)|a))
                throw Invalid();
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
        { throw Invalid(); }
        return Convert.ToHexStringLower(digest.GetHashAndReset());
    }

    private static CompressionFailure Invalid() => new("invalid_png");
    private static CompressionFailure Unsupported() => new("image_metadata_profile_unsupported");
    private static uint[] MakeCrcTable()
    {
        var result = new uint[256];
        for (uint i=0;i<256;i++)
        {
            uint value=i;
            for(int bit=0;bit<8;bit++) value=(value&1)!=0 ? 0xedb88320U^(value>>1) : value>>1;
            result[i]=value;
        }
        return result;
    }
    private static uint Crc(ReadOnlySpan<byte> data)
    {
        uint value=0xffffffff;
        foreach(byte b in data) value=CrcTable[(value^b)&255]^(value>>8);
        return value^0xffffffff;
    }
}
