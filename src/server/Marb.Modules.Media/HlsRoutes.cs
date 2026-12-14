using System.Text.RegularExpressions;
using Marb.Contracts;
using Microsoft.AspNetCore.WebUtilities;

namespace Marb.Modules.Media;

/// Validate every provider-generated HLS URL, then replace all playlist URI lines/
/// quoted URI attributes with gateway-only authenticated links. No arbitrary proxy.
public static partial class HlsRoutes
{
    [GeneratedRegex(@"^(?:master|main|live)\.m3u8$|^hls1/[A-Za-z0-9_-]{1,128}/[A-Za-z0-9_-]{1,128}\.(?:ts|mp4|m4s|aac)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RoutePattern();
    [GeneratedRegex("(?<![A-Za-z0-9_-])URI=\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UriAttribute();
    [GeneratedRegex("(?<![A-Za-z0-9_-])URI=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnyUriAttribute();

    public static string Validate(Uri origin, Uri current, string value, Guid item)
    {
        if (value.Length is < 1 or > 8192 || value.Any(char.IsControl) || value.Contains('\\') ||
            !Uri.TryCreate(current, value, out var uri) || !JellyfinClient.SameOrigin(origin, uri) ||
            uri.Fragment.Length != 0 || uri.AbsolutePath.Contains('%'))
            throw Invalid();
        var parts = uri.AbsolutePath.TrimStart('/').Split('/');
        if (parts.Length < 3 || !(parts[0].Equals("Videos", StringComparison.OrdinalIgnoreCase) ||
                parts[0].Equals("Audio", StringComparison.OrdinalIgnoreCase)) ||
            !Guid.TryParse(parts[1], out var id) || id != item ||
            !RoutePattern().IsMatch(string.Join('/', parts.Skip(2))))
            throw Invalid();
        // Provider-generated query is never exposed. Remove credentials; reject
        // parameters that could override item identity or open a remote source.
        var query = QueryHelpers.ParseQuery(uri.Query);
        foreach (var key in query.Keys)
        {
            if (key.Equals("itemId", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("userId", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("liveStreamId", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("url", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("path", StringComparison.OrdinalIgnoreCase))
                throw Invalid();
        }
        var clean = query.Where(p => !new[] {"api_key","token","X-Emby-Token","Authorization"}
            .Contains(p.Key, StringComparer.OrdinalIgnoreCase))
            .SelectMany(p => p.Value.Select(v => new KeyValuePair<string, string?>(p.Key, v)));
        return QueryHelpers.AddQueryString(uri.AbsolutePath, clean);
    }

    public static string Rewrite(string playlist, Func<string, string> rewrite)
    {
        if (!playlist.StartsWith("#EXTM3U", StringComparison.Ordinal) ||
            playlist.Length > 2 * 1024 * 1024) throw Invalid();
        var lines = playlist.Replace("\r\n", "\n").Split('\n');
        if (lines.Length > 50_000) throw Invalid();
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("#EXT-X-KEY", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("#EXT-X-SESSION-KEY", StringComparison.OrdinalIgnoreCase))
                throw Invalid(); // no encrypted/DRM stream support
            if (!line.StartsWith('#')) { lines[i] = rewrite(line); continue; }
            if (AnyUriAttribute().Matches(line).Count != UriAttribute().Matches(line).Count)
                throw Invalid(); // unsupported unquoted or malformed URI attributes
            lines[i] = UriAttribute().Replace(line, match => "URI=\"" + rewrite(match.Groups[1].Value) + "\"");
        }
        return string.Join('\n', lines);
    }

    private static MarbException Invalid() =>
        new(502, "media_hls_route_invalid", "Unsupported or unsafe media playlist route.");
}
