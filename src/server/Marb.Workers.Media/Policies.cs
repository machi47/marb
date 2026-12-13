using System.Text.Json.Serialization;

namespace Marb.Workers.Media;

[JsonConverter(typeof(JsonStringEnumConverter<CompressionMode>))]
public enum CompressionMode { PreserveOriginal, ReversibleArchive, PixelLossless, VideoQuality, VideoBitrate, VideoDownscale }

[JsonConverter(typeof(JsonStringEnumConverter<SourceFormat>))]
public enum SourceFormat { Other, Ppm, Mp4, Png }

public sealed record CompressionSpec(
    CompressionMode Mode, long MaxOutputBytes = 0, int? Crf = null,
    int? BitrateKbps = null, int? Width = null, int? Height = null,
    bool PreferHardware = false, bool ReplaceOriginal = false)
{
    public void Validate(ProcessingLimits limits)
    {
        if (!Enum.IsDefined(Mode) || ReplaceOriginal)
            throw new CompressionFailure("replacement_not_supported");
        if (Mode == CompressionMode.PreserveOriginal)
        {
            if (MaxOutputBytes != 0 || Crf.HasValue || BitrateKbps.HasValue ||
                Width.HasValue || Height.HasValue || PreferHardware)
                throw new CompressionFailure("invalid_policy");
            return;
        }
        if (MaxOutputBytes <= 0 || MaxOutputBytes > limits.MaxOutputBytes)
            throw new CompressionFailure("invalid_output_limit");
        bool dimensions = Width.HasValue || Height.HasValue;
        if (Mode == CompressionMode.VideoDownscale)
        {
            if (Width is not (>= 2 and <= 4096) || Height is not (>= 2 and <= 4096) ||
                Width.Value % 2 != 0 || Height.Value % 2 != 0)
                throw new CompressionFailure("invalid_dimensions");
        }
        else if (dimensions) throw new CompressionFailure("invalid_dimensions");
        if (Mode is CompressionMode.VideoQuality or CompressionMode.VideoDownscale)
        {
            if (Crf is not (>= 18 and <= 35) || BitrateKbps.HasValue || PreferHardware)
                throw new CompressionFailure("invalid_quality");
        }
        else if (Mode == CompressionMode.VideoBitrate)
        {
            if (BitrateKbps is not (>= 128 and <= 100_000) || Crf.HasValue)
                throw new CompressionFailure("invalid_bitrate");
        }
        else if (Crf.HasValue || BitrateKbps.HasValue || PreferHardware)
            throw new CompressionFailure("invalid_policy");
    }
}

public sealed record ProcessingLimits(
    long MaxInputBytes = 1L << 30, long MaxOutputBytes = 1L << 30,
    int MaxPixels = 16_777_216, int MaxVideoFrames = 36_000,
    int MaxVideoSeconds = 600, int Threads = 2, int TimeoutSeconds = 900)
{
    public void Validate()
    {
        if (MaxInputBytes <= 0 || MaxInputBytes > 16L << 30 ||
            MaxOutputBytes <= 0 || MaxOutputBytes > 16L << 30 ||
            MaxPixels is < 4 or > 67_108_864 || MaxVideoFrames is < 1 or > 100_000 ||
            MaxVideoSeconds is < 1 or > 3600 || Threads is < 1 or > 8 ||
            TimeoutSeconds is < 10 or > 3600)
            throw new ArgumentOutOfRangeException(nameof(ProcessingLimits));
    }
}

public sealed record OriginalInfo(long Bytes, string Sha256, SourceFormat Format,
    DateTimeOffset ModifiedUtc, bool HasPairedAssets = false);

public sealed record ArtifactReceipt(CompressionMode Mode, string Codec, long InputBytes,
    string InputSha256, long OutputBytes, string OutputSha256, DateTimeOffset OriginalModifiedUtc,
    long WallMilliseconds, bool ExactByteRestorationVerified, bool ExactPixelsVerified,
    string? QualityMetric = null, double? QualityValue = null);

public sealed record PreparedArtifact(string Path, ArtifactReceipt Receipt);

public sealed class CompressionFailure : Exception
{
    public CompressionFailure(string code) : base(code) => Code = code;
    public string Code { get; }
}
