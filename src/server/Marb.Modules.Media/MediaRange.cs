using System.Net;
using System.Net.Http.Headers;
using Marb.Contracts;

namespace Marb.Modules.Media;

/// Validate upstream range semantics before any response bytes are forwarded.
internal static class MediaRange
{
    public static RangeItemHeaderValue? Parse(string range)
    {
        if (range.Length == 0) return null;
        if (range.Length > 128 || !RangeHeaderValue.TryParse(range, out var parsed) ||
            !parsed.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || parsed.Ranges.Count != 1)
            throw BadRequest();
        var r = parsed.Ranges.Single();
        if (r.From is null && r.To is null || r.From is null && r.To == 0 ||
            r.From is long from && r.To is long to && from > to)
            throw BadRequest();
        return r;
    }

    public static void Validate(RangeItemHeaderValue? requested, HttpResponseMessage response)
    {
        var c = response.Content.Headers.ContentRange;
        var n = response.Content.Headers.ContentLength;
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            if (requested is null || c is null || c.Unit != "bytes" || c.HasRange ||
                !c.HasLength || c.Length is not long length || length < 0 ||
                length > 0 && (requested.From is not long start || start < length))
                throw Invalid();
            return;
        }
        if (requested is null)
        {
            if (response.StatusCode != HttpStatusCode.OK || c is not null) throw Invalid();
            return;
        }
        if (response.StatusCode != HttpStatusCode.PartialContent || c is null ||
            c.Unit != "bytes" || c.From is not long first || c.To is not long last ||
            c.Length is not long total || total <= 0 || first < 0 || last < first || last >= total ||
            n != last - first + 1)
            throw Invalid();
        long expectedFirst, expectedLast;
        if (requested.From is long begin)
        {
            expectedFirst = begin;
            expectedLast = Math.Min(requested.To ?? total - 1, total - 1);
        }
        else
        {
            expectedFirst = Math.Max(0, total - requested.To!.Value);
            expectedLast = total - 1;
        }
        if (first != expectedFirst || last != expectedLast) throw Invalid();
    }

    public static string SafeExtension(string mediaType) => mediaType.ToLowerInvariant() switch
    {
        "video/mp4" => ".mp4", "video/x-matroska" => ".mkv", "video/webm" => ".webm",
        "audio/mpeg" => ".mp3", "audio/flac" or "audio/x-flac" => ".flac",
        "audio/wav" or "audio/x-wav" => ".wav", "audio/mp4" => ".m4a",
        "audio/ogg" => ".ogg", _ => ".bin"
    };

    private static MarbException BadRequest() => new(400, "invalid_range", "Only one valid byte range is supported.");
    private static MarbException Invalid() => new(502, "media_range_mismatch", "The provider returned an inconsistent byte range.");
}
