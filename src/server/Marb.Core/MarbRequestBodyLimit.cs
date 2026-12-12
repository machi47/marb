namespace Marb.Core;

/// Set on a streaming endpoint with WithMetadata(new MarbRequestBodyLimit(bytes)).
/// Applied before binding; the module must still enforce checksum, quota and actual byte count.
public sealed record MarbRequestBodyLimit
{
    public long Bytes { get; }
    public MarbRequestBodyLimit(long bytes)
    {
        if(bytes<1 || bytes>64L*1024*1024)
            throw new ArgumentOutOfRangeException(nameof(bytes),"Maximum endpoint body is 64 MiB.");
        Bytes=bytes;
    }
}
