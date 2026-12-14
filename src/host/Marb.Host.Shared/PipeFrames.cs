using System.Buffers.Binary;
using System.Text.Json;

namespace Marb.Host.Shared;

public static class PipeFrames
{
    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken ct)
    {
        byte[] prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, ct).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length <= 0 || length > HostWire.MaximumMessageBytes)
            throw new InvalidDataException("Invalid frame length.");
        byte[] payload = new byte[length];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(payload, HostWire.Json)
            ?? throw new InvalidDataException("Missing payload.");
    }

    public static async Task WriteAsync<T>(Stream stream, T value, CancellationToken ct)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(value, HostWire.Json);
        if (payload.Length == 0 || payload.Length > HostWire.MaximumMessageBytes)
            throw new InvalidDataException("Invalid frame length.");
        byte[] prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, payload.Length);
        await stream.WriteAsync(prefix, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}
