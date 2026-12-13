using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Marb.Workers.Media;

public sealed record EncoderCapability(string Codec, string Backend, bool Available, string? Reason);
public sealed record NativeCapabilities(bool ProbeAvailable, bool PixelLosslessAvailable,
    IReadOnlyList<EncoderCapability> Encoders, bool SeekableOutputAvailable);

/// Conservative v0.1 native profile. Never changes provider originals. Unknown metadata,
/// formats, HDR, rotation, unsupported streams or timing changes fail closed.
public sealed partial class NativeCodec(VerifiedTools tools, ProcessingLimits limits) : IMediaCodec
{
    private static readonly string[] ColorFields = ["color_range", "color_space", "color_transfer", "color_primaries", "chroma_location"];
    private static readonly HashSet<string> StructuralTags = new(StringComparer.OrdinalIgnoreCase)
    { "major_brand", "minor_version", "compatible_brands", "encoder", "vendor_id" };
    private static readonly string[] Hardware = ["h264_nvenc", "h264_qsv", "h264_amf", "h264_vaapi"];
    private PinnedExecutable? Ffmpeg => tools.Config.Ffmpeg;
    private PinnedExecutable? Ffprobe => tools.Config.Ffprobe;

    public async Task<NativeCapabilities> DiscoverAsync(string workspace, CancellationToken ct)
    {
        await tools.VerifyAsync(Ffmpeg, workspace, false, ct);
        await tools.VerifyAsync(Ffprobe, workspace, false, ct);
        string listing = await tools.TextAsync(Ffmpeg, ["-hide_banner", "-encoders"], workspace, 256 * 1024, ct);
        var result = new List<EncoderCapability>();
        foreach (string encoder in new[] { "libx264" }.Concat(Hardware))
        {
            string backend = encoder switch
            {
                "libx264" => "software", "h264_nvenc" => "nvidia",
                "h264_qsv" => "intel", "h264_amf" => "amd", _ => "vaapi"
            };
            if (!Regex.IsMatch(listing, @"(?m)^\s*V\S{5}\s+" + Regex.Escape(encoder) + @"\s") ||
                (encoder == "h264_vaapi" && string.IsNullOrWhiteSpace(tools.Config.VaapiDevice)))
            {
                result.Add(new(encoder, backend, false, "encoder_not_configured")); continue;
            }
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var args = BaseArgs(encoder);
                args.AddRange(["-f", "lavfi", "-i", "color=c=black:s=128x128:r=24",
                    "-frames:v", "4", "-c:v", encoder, "-threads", limits.Threads.ToString(CultureInfo.InvariantCulture)]);
                args.AddRange(VideoEncoderArgs(encoder, new(CompressionMode.VideoBitrate, 1024 * 1024, BitrateKbps: 512)));
                args.AddRange(["-f", "h264", "pipe:1"]);
                using var output = new MemoryStream();
                await tools.RunAsync(Ffmpeg, args, workspace, output, 1024 * 1024, timeout.Token);
                result.Add(new(encoder, backend, output.Length > 0, output.Length > 0 ? null : "empty_encoder_output"));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { result.Add(new(encoder, backend, false, "encoder_smoke_timeout")); }
            catch (CompressionFailure e)
            { result.Add(new(encoder, backend, false, e.Code)); }
        }
        // PNG smoke is independent of the video encoder list.
        bool pixel = false;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            using var output = new MemoryStream();
            await tools.RunAsync(Ffmpeg, ["-nostdin", "-v", "error", "-f", "lavfi", "-i",
                "color=c=red:s=16x16", "-frames:v", "1", "-threads", "1", "-c:v", "png",
                "-f", "image2pipe", "pipe:1"], workspace, output, 1024 * 1024, deadline.Token);
            pixel = output.Length > 8;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (CompressionFailure) { }
        return new(true, pixel, result, tools.SupportsSeekableOutput);
    }

    public async Task<(string Codec, bool PixelExact)> EncodeAsync(string input, string output,
        OriginalInfo info, CompressionSpec spec, string workspace, CancellationToken ct)
    {
        await tools.VerifyAsync(Ffmpeg, workspace, false, ct);
        await tools.VerifyAsync(Ffprobe, workspace, false, ct);
        if (spec.Mode == CompressionMode.PixelLossless)
        {
            if (info.Format == SourceFormat.Png)
            {
                var geometry = await PngLosslessRepacker.RepackAsync(input, output, spec.MaxOutputBytes, limits, ct);
                string beforePixels = await HashPngPixelsAsync(input, geometry.Width, geometry.Height, workspace, ct);
                string afterPixels = await HashPngPixelsAsync(output, geometry.Width, geometry.Height, workspace, ct);
                if (!BoundedIo.SameHash(beforePixels, afterPixels))
                    throw new CompressionFailure("pixel_validation_failed");
                return ("png-zlib-repack", true);
            }
            if (info.Format != SourceFormat.Ppm) throw new CompressionFailure("image_metadata_profile_unsupported");
            return (await EncodePpmAsync(input, output, spec, workspace, ct), true);
        }
        if (info.Format != SourceFormat.Mp4) throw new CompressionFailure("video_format_unsupported");
        await ValidateMp4HeaderAsync(input, ct);
        using var before = await ProbeAsync(input, workspace, ct);
        JsonElement src = before.RootElement;
        JsonElement video = ValidateSource(src, spec);
        var sourceFrames = await FramesAsync(input, workspace, ct);
        if (sourceFrames.Length == 0 || sourceFrames.Length > limits.MaxVideoFrames)
            throw new CompressionFailure("frame_limit_exceeded");
        if (!tools.SupportsSeekableOutput && src.GetProperty("streams").GetArrayLength() != 1)
            throw new CompressionFailure("seekable_output_required");
        var sourcePackets = await CopiedPacketsAsync(input, src, workspace, ct);
        // Hardware quality is not equated to CRF. Use hardware only for explicit bitrate.
        var encoders = new List<string>();
        if (spec.PreferHardware && spec.Mode == CompressionMode.VideoBitrate)
        {
            var capabilities = await DiscoverAsync(workspace, ct);
            encoders.AddRange(capabilities.Encoders.Where(e => e.Available && e.Backend != "software").Select(e => e.Codec));
        }
        encoders.Add("libx264");
        foreach (string encoder in encoders)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await EncodeVideoAsync(input, output, spec, video, encoder, workspace, ct);
                using var after = await ProbeAsync(output, workspace, ct);
                ValidateOutput(src, after.RootElement, spec);
                double[] dstFrames = await FramesAsync(output, workspace, ct);
                if (sourceFrames.Length != dstFrames.Length ||
                    sourceFrames.Where((t, i) => Math.Abs(t - dstFrames[i]) > 0.002).Any())
                    throw new CompressionFailure("video_timing_changed");
                var dstPackets = await CopiedPacketsAsync(output, after.RootElement, workspace, ct);
                if (!sourcePackets.SequenceEqual(dstPackets, StringComparer.Ordinal))
                    throw new CompressionFailure("copied_stream_changed");
                await tools.RunAsync(Ffmpeg, ["-nostdin", "-v", "error", "-xerror", "-max_alloc", "134217728",
                    "-protocol_whitelist", "file,pipe", "-f", "mov", "-threads", N(limits.Threads),
                    "-err_detect", "explode", "-i", output, "-map", "0:v:0", "-map", "0:a?", "-f", "null", "pipe:1"],
                    workspace, Stream.Null, 1024, ct);
                return (encoder, false);
            }
            catch (CompressionFailure e) when (encoder != "libx264" &&
                e.Code is "native_failed" or "native_timeout" or "native_unavailable" or "video_timing_changed" or
                    "copied_stream_changed" or "video_validation_failed" or "metadata_changed")
            {
                // A failed accelerator never publishes; retry software from immutable input.
                File.Delete(output);
            }
        }
        throw new CompressionFailure("video_encoding_failed");
    }

    private async Task<string> EncodePpmAsync(string input, string output, CompressionSpec spec,
        string workspace, CancellationToken ct)
    {
        // Strict metadata-free P6, 8-bit RGB only; no arbitrary image loaders or silent EXIF loss.
        await using var source = BoundedIo.OpenRead(input);
        var header = new List<byte>(64);
        int lines = 0;
        byte[] one = new byte[1];
        while (lines < 3 && header.Count < 100)
        {
            if (await source.ReadAsync(one, ct) != 1) throw new CompressionFailure("invalid_image");
            header.Add(one[0]); if (one[0] == 10) lines++;
        }
        Match match = Regex.Match(Encoding.ASCII.GetString(header.ToArray()), @"\AP6\n([1-9][0-9]{0,5}) ([1-9][0-9]{0,5})\n255\n\z");
        if (!match.Success) throw new CompressionFailure("image_metadata_profile_unsupported");
        int width = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        int height = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        long pixels = (long)width * height, pixelBytes = checked(pixels * 3);
        if (pixels > limits.MaxPixels || source.Length - source.Position != pixelBytes)
            throw new CompressionFailure("invalid_image");
        string inputHash = (await BoundedIo.HashBoundedAsync(source, pixelBytes, ct)).Sha256;
        string encoder = "ffmpeg-png";
        // Linux vips PNG writes via a pipe, so the parent enforces the same hard output byte cap.
        // On Windows, or absent vips, FFmpeg supplies the validated CPU fallback.
        if (tools.Config.Vips is not null && OperatingSystem.IsLinux())
        {
            try
            {
                await tools.VerifyAsync(tools.Config.Vips, workspace, true, ct);
                await WriteNativeAsync(tools.Config.Vips, ["--vips-concurrency=" + N(limits.Threads),
                    "pngsave", input, "/dev/stdout", "--compression=9"], output, workspace, spec.MaxOutputBytes, ct);
                await VerifyPngAsync(output, width, height, pixelBytes, inputHash, workspace, ct);
                return "libvips-png";
            }
            catch (CompressionFailure e) when (e.Code is "native_failed" or "native_unavailable" or "pixel_validation_failed")
            { File.Delete(output); }
        }
        await WriteNativeAsync(Ffmpeg, ["-nostdin", "-v", "error", "-xerror", "-max_alloc", "134217728",
            "-protocol_whitelist", "file,pipe", "-f", "ppm_pipe", "-threads", N(limits.Threads), "-i", input,
            "-frames:v", "1", "-threads", N(limits.Threads), "-c:v", "png", "-pix_fmt", "rgb24",
            "-compression_level", "9", "-pred", "mixed", "-f", "image2pipe", "pipe:1"],
            output, workspace, spec.MaxOutputBytes, ct);
        await VerifyPngAsync(output, width, height, pixelBytes, inputHash, workspace, ct);
        return encoder;
    }

    private async Task<string> HashPngPixelsAsync(string path, int width, int height,
        string workspace, CancellationToken ct)
    {
        string probe = await tools.TextAsync(Ffprobe, ["-v", "error", "-max_alloc", "134217728",
            "-protocol_whitelist", "file,pipe", "-f", "png_pipe", "-show_streams", "-of", "json", path],
            workspace, 256 * 1024, ct);
        using var doc = JsonDocument.Parse(probe);
        var streams = doc.RootElement.GetProperty("streams");
        if (streams.GetArrayLength() != 1) throw new CompressionFailure("pixel_validation_failed");
        var stream = streams[0];
        if (S(stream, "codec_name") != "png" || I(stream, "width") != width || I(stream, "height") != height ||
            S(stream, "pix_fmt") is not ("rgb24" or "rgba" or "gray" or "ya8"))
            throw new CompressionFailure("pixel_validation_failed");
        long bytes = checked((long)width * height * 4);
        using var sink = new HashSink();
        await tools.RunAsync(Ffmpeg, ["-nostdin", "-v", "error", "-xerror", "-max_alloc", "134217728",
            "-protocol_whitelist", "file,pipe", "-f", "png_pipe", "-threads", N(limits.Threads),
            "-err_detect", "explode", "-i", path, "-frames:v", "1", "-threads", "1",
            "-pix_fmt", "rgba", "-f", "rawvideo", "pipe:1"], workspace, sink, bytes, ct);
        if (sink.Length != bytes) throw new CompressionFailure("pixel_validation_failed");
        return sink.Finish();
    }

    private async Task VerifyPngAsync(string output, int width, int height, long pixelBytes,
        string expectedHash, string workspace, CancellationToken ct)
    {
        string probe = await tools.TextAsync(Ffprobe, ["-v", "error", "-protocol_whitelist", "file,pipe",
            "-f", "png_pipe", "-show_streams", "-of", "json", output], workspace, 256 * 1024, ct);
        using var doc = JsonDocument.Parse(probe);
        var stream = doc.RootElement.GetProperty("streams").EnumerateArray().Single();
        if (S(stream, "codec_name") != "png" || I(stream, "width") != width ||
            I(stream, "height") != height || S(stream, "pix_fmt") != "rgb24")
            throw new CompressionFailure("pixel_validation_failed");
        using var sink = new HashSink();
        await tools.RunAsync(Ffmpeg, ["-nostdin", "-v", "error", "-xerror", "-max_alloc", "134217728",
            "-protocol_whitelist", "file,pipe", "-f", "png_pipe", "-threads", N(limits.Threads),
            "-err_detect", "explode", "-i", output, "-frames:v", "1", "-threads", "1",
            "-pix_fmt", "rgb24", "-f", "rawvideo", "pipe:1"], workspace, sink, pixelBytes, ct);
        if (sink.Length != pixelBytes || !BoundedIo.SameHash(sink.Finish(), expectedHash))
            throw new CompressionFailure("pixel_validation_failed");
    }

    private async Task EncodeVideoAsync(string input, string output, CompressionSpec spec,
        JsonElement video, string encoder, string workspace, CancellationToken ct)
    {
        var args = BaseArgs(encoder);
        args.AddRange(["-protocol_whitelist", "file,pipe", "-f", "mov", "-threads", N(limits.Threads),
            "-noautorotate", "-err_detect", "explode", "-i", input,
            "-map", "0", "-map_metadata", "0", "-map_chapters", "0", "-c", "copy",
            "-c:v", encoder, "-threads", N(limits.Threads)]);
        args.AddRange(VideoEncoderArgs(encoder, spec));
        if (spec.Mode == CompressionMode.VideoDownscale)
            args.AddRange(["-vf", $"scale={spec.Width}:{spec.Height}:flags=lanczos,setsar=1"]);
        args.AddRange(["-bf", "0", "-fps_mode", "passthrough", "-enc_time_base", "demux"]);
        foreach (var pair in new[] { ("color_range", "-color_range"), ("color_space", "-colorspace"),
            ("color_transfer", "-color_trc"), ("color_primaries", "-color_primaries"), ("chroma_location", "-chroma_sample_location") })
        {
            string value = S(video, pair.Item1);
            if (value != "" && value != "unknown" && value != "unspecified")
                args.AddRange([pair.Item2, value]);
        }
        // Standard MP4 preserves AAC edit-list/priming and mov_text packet timing.
        // The host must enforce a hard OS file-size limit. Fragmented pipe output is
        // available for video-only sources when no seekable runner is qualified.
        if (tools.SupportsSeekableOutput)
        {
            args.AddRange(["-movflags", "+faststart+use_metadata_tags", "-f", "mp4", "-n", output]);
            await tools.RunFileAsync(Ffmpeg, args, workspace, output, spec.MaxOutputBytes, ct);
        }
        else
        {
            args.AddRange(["-movflags", "+frag_keyframe+delay_moov+default_base_moof+use_metadata_tags",
                "-f", "mp4", "pipe:1"]);
            await WriteNativeAsync(Ffmpeg, args, output, workspace, spec.MaxOutputBytes, ct);
        }
    }

    private List<string> BaseArgs(string encoder)
    {
        var args = new List<string> { "-nostdin", "-v", "error", "-xerror", "-max_alloc", "134217728",
            "-filter_threads", N(limits.Threads) };
        if (encoder == "h264_vaapi")
        {
            string? device = tools.Config.VaapiDevice;
            if (!OperatingSystem.IsLinux() || device is null ||
                !Regex.IsMatch(device, @"\A/dev/dri/renderD[0-9]+\z"))
                throw new CompressionFailure("native_unavailable");
            args.AddRange(["-vaapi_device", device]);
        }
        return args;
    }

    private static List<string> VideoEncoderArgs(string encoder, CompressionSpec spec)
    {
        var a = new List<string>();
        if (encoder == "libx264") a.AddRange(["-preset", "medium"]);
        if (encoder == "h264_vaapi") a.AddRange(["-vf", "format=nv12,hwupload"]);
        else a.AddRange(["-pix_fmt", encoder == "h264_qsv" ? "nv12" : "yuv420p"]);
        if (spec.Mode == CompressionMode.VideoBitrate) a.AddRange(["-b:v", N(spec.BitrateKbps!.Value) + "k"]);
        else a.AddRange(["-crf", N(spec.Crf!.Value)]);
        return a;
    }

    private async Task WriteNativeAsync(PinnedExecutable? executable, IReadOnlyList<string> args,
        string output, string workspace, long cap, CancellationToken ct)
    {
        await using var file = BoundedIo.Create(output);
        await tools.RunAsync(executable, args, workspace, new LimitedWriter(file, cap), cap, ct);
        await file.FlushAsync(ct);
        file.Flush(true);
        if (file.Length == 0) throw new CompressionFailure("native_failed");
    }

    private static async Task ValidateMp4HeaderAsync(string path, CancellationToken ct)
    {
        await using var file = BoundedIo.OpenRead(path);
        byte[] header = new byte[12];
        try { await file.ReadExactlyAsync(header, ct); }
        catch (EndOfStreamException) { throw new CompressionFailure("invalid_video"); }
        if (!header.AsSpan(4, 4).SequenceEqual("ftyp"u8))
            throw new CompressionFailure("video_format_unsupported");
    }

    private async Task<JsonDocument> ProbeAsync(string path, string workspace, CancellationToken ct)
    {
        string json = await tools.TextAsync(Ffprobe, ["-v", "error", "-max_alloc", "134217728",
            "-protocol_whitelist", "file,pipe", "-f", "mov", "-show_streams", "-show_format",
            "-show_chapters", "-of", "json", path], workspace, 512 * 1024, ct);
        try { return JsonDocument.Parse(json); }
        catch (JsonException) { throw new CompressionFailure("invalid_video"); }
    }

    private JsonElement ValidateSource(JsonElement root, CompressionSpec spec)
    {
        JsonElement[] streams = root.GetProperty("streams").EnumerateArray().ToArray();
        if (streams.Length is < 1 or > 8 || streams.Count(s => S(s, "codec_type") == "video") != 1 ||
            root.GetProperty("chapters").GetArrayLength() != 0)
            throw new CompressionFailure("video_metadata_profile_unsupported");
        foreach (var s in streams)
        {
            string type = S(s, "codec_type"), codec = S(s, "codec_name");
            if ((type, codec) is not (("video", "h264") or ("video", "mpeg4") or ("audio", "aac") or ("subtitle", "mov_text")) ||
                (s.TryGetProperty("side_data_list", out var side) && side.GetArrayLength() != 0) ||
                (s.TryGetProperty("disposition", out var d) && d.EnumerateObject().Any(p => p.Name != "default" && p.Value.GetInt32() != 0)))
                throw new CompressionFailure("video_metadata_profile_unsupported");
        }
        JsonElement video = streams.Single(s => S(s, "codec_type") == "video");
        int width = I(video, "width"), height = I(video, "height");
        if (width <= 0 || height <= 0 || (long)width * height > limits.MaxPixels ||
            S(video, "pix_fmt") != "yuv420p" || S(video, "field_order") is not ("" or "unknown" or "progressive") ||
            S(video, "sample_aspect_ratio") is not ("" or "N/A" or "1:1") ||
            S(video, "color_transfer") is not ("" or "unknown" or "bt709" or "smpte170m" or "bt470bg") ||
            S(video, "color_primaries") is not ("" or "unknown" or "bt709" or "smpte170m" or "bt470bg") ||
            S(video, "color_space") is not ("" or "unknown" or "bt709" or "smpte170m" or "bt470bg") ||
            S(video, "color_range") is not ("" or "unknown" or "tv" or "pc") ||
            S(video, "chroma_location") is not ("" or "unknown" or "left" or "center" or "topleft" or "top" or "bottomleft" or "bottom"))
            throw new CompressionFailure("video_color_or_geometry_unsupported");
        double duration = D(root.GetProperty("format"), "duration");
        if (!double.IsFinite(duration) || duration <= 0 || duration > limits.MaxVideoSeconds)
            throw new CompressionFailure("video_duration_unsupported");
        if (spec.Mode == CompressionMode.VideoDownscale)
        {
            int w = spec.Width!.Value, h = spec.Height!.Value;
            if (w > width || h > height || (w == width && h == height) ||
                Math.Abs((double)w / h / ((double)width / height) - 1) > 0.01)
                throw new CompressionFailure("downscale_geometry_unsupported");
        }
        else if (width % 2 != 0 || height % 2 != 0)
            throw new CompressionFailure("odd_dimensions_require_explicit_downscale");
        return video;
    }

    private static void ValidateOutput(JsonElement source, JsonElement output, CompressionSpec spec)
    {
        var before = source.GetProperty("streams").EnumerateArray().ToArray();
        var after = output.GetProperty("streams").EnumerateArray().ToArray();
        if (before.Length != after.Length || output.GetProperty("chapters").GetArrayLength() != 0)
            throw new CompressionFailure("video_validation_failed");
        CheckTags(source.GetProperty("format"), output.GetProperty("format"));
        for (int i = 0; i < before.Length; i++)
        {
            var a = before[i]; var b = after[i]; string type = S(a, "codec_type");
            if (type != S(b, "codec_type")) throw new CompressionFailure("video_validation_failed");
            CheckTags(a, b);
            if (S(a, "sample_aspect_ratio") is "1:1" && S(b, "sample_aspect_ratio") != "1:1" && type == "video")
                throw new CompressionFailure("video_validation_failed");
            if (a.TryGetProperty("disposition", out var ad) && b.TryGetProperty("disposition", out var bd) &&
                ad.EnumerateObject().Any(p => I(bd, p.Name) != p.Value.GetInt32()))
                throw new CompressionFailure("metadata_changed");
            if (type != "video")
            {
                if (S(a, "codec_name") != S(b, "codec_name") || S(a, "sample_rate") != S(b, "sample_rate") ||
                    I(a, "channels") != I(b, "channels") ||
                    !Near(D(a, "start_time"), D(b, "start_time"), .002) ||
                    !Near(D(a, "duration"), D(b, "duration"), .002))
                    throw new CompressionFailure("copied_stream_changed");
                continue;
            }
            if (S(b, "codec_name") != "h264" || S(b, "pix_fmt") != "yuv420p" ||
                I(b, "width") != (spec.Width ?? I(a, "width")) ||
                I(b, "height") != (spec.Height ?? I(a, "height")) ||
                !Near(D(a, "start_time"), D(b, "start_time"), .002) ||
                !Near(D(a, "duration"), D(b, "duration"), .002))
                throw new CompressionFailure("video_validation_failed");
            foreach (string field in ColorFields)
                if (Normalize(S(a, field)) != Normalize(S(b, field)))
                    throw new CompressionFailure("metadata_changed");
        }
    }

    private static void CheckTags(JsonElement a, JsonElement b)
    {
        if (!a.TryGetProperty("tags", out var tags)) return;
        foreach (var tag in tags.EnumerateObject())
        {
            if (StructuralTags.Contains(tag.Name)) continue;
            if (!b.TryGetProperty("tags", out var other) || S(other, tag.Name) != tag.Value.GetString())
                throw new CompressionFailure("metadata_changed");
        }
    }

    private async Task<double[]> FramesAsync(string path, string workspace, CancellationToken ct)
    {
        string json = await tools.TextAsync(Ffprobe, ["-v", "error", "-max_alloc", "134217728",
            "-protocol_whitelist", "file,pipe", "-f", "mov", "-threads", N(limits.Threads),
            "-select_streams", "v:0", "-show_frames", "-show_entries", "frame=best_effort_timestamp_time",
            "-of", "json", path], workspace, Math.Min(16 * 1024 * 1024, limits.MaxVideoFrames * 160 + 4096), ct);
        using var doc = JsonDocument.Parse(json);
        var frames = doc.RootElement.GetProperty("frames").EnumerateArray().ToArray();
        if (frames.Length > limits.MaxVideoFrames) throw new CompressionFailure("frame_limit_exceeded");
        if (frames.Any(f => f.TryGetProperty("side_data_list", out var side) &&
            side.EnumerateArray().Any(d => S(d, "side_data_type") != "H.26[45] User Data Unregistered SEI message")))
            throw new CompressionFailure("video_frame_metadata_unsupported");
        var times = frames.Select(f => D(f, "best_effort_timestamp_time")).ToArray();
        if (times.Any(t => !double.IsFinite(t)) ||
            times.Where((t, i) => i > 0 && t <= times[i - 1]).Any())
            throw new CompressionFailure("video_timing_unsupported");
        return times;
    }

    private async Task<string[]> CopiedPacketsAsync(string path, JsonElement root, string workspace, CancellationToken ct)
    {
        var signatures = new List<string>();
        foreach (var stream in root.GetProperty("streams").EnumerateArray())
        {
            if (S(stream, "codec_type") == "video") continue;
            string json = await tools.TextAsync(Ffprobe, ["-v", "error", "-max_alloc", "134217728",
                "-protocol_whitelist", "file,pipe", "-f", "mov", "-select_streams", N(I(stream, "index")),
                "-show_packets", "-show_data_hash", "sha256",
                "-show_entries", "packet=pts_time,dts_time,duration_time,data_hash,side_data_list",
                "-of", "json", path], workspace, 16 * 1024 * 1024, ct);
            // Compact property-value comparison, including side data and exact packet timestamps.
            using var doc = JsonDocument.Parse(json);
            var packets = doc.RootElement.GetProperty("packets");
            signatures.Add(JsonSerializer.Serialize(packets));
        }
        return signatures.ToArray();
    }

    private static string Normalize(string s) => s is "" or "unknown" or "unspecified" ? "" : s;
    private static bool Near(double a, double b, double tolerance) =>
        double.IsFinite(a) && double.IsFinite(b) && Math.Abs(a - b) <= tolerance;
    private static string S(JsonElement e, string k) =>
        e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static int I(JsonElement e, string k) =>
        e.TryGetProperty(k, out var v) && v.TryGetInt32(out int value) ? value : 0;
    private static double D(JsonElement e, string k) =>
        double.TryParse(S(e, k), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : double.NaN;
    private static string N(int i) => i.ToString(CultureInfo.InvariantCulture);

    private sealed class HashSink : Stream
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long length;
        public string Finish() => Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        public override void Write(byte[] buffer, int offset, int count)
        { hash.AppendData(buffer, offset, count); length += count; }
        public override void Write(ReadOnlySpan<byte> buffer)
        { hash.AppendData(buffer); length += buffer.Length; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        { ct.ThrowIfCancellationRequested(); Write(buffer.Span); return ValueTask.CompletedTask; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => length;
        public override long Position { get => length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long l) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) hash.Dispose(); base.Dispose(disposing); }
    }
}
