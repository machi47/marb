using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Marb.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace Marb.Modules.Media;

internal sealed class MediaGateway(JellyfinClient jellyfin, ICurrentPrincipal identity,
    IResourceAuthorizer auth, IDataProtectionProvider protection, IOptionsMonitor<MediaOptions> options,
    IServiceProvider services, IMediaCredentialResolver credentials)
{
    private readonly IDataProtector references = protection.CreateProtector("Marb.Media.Reference.v1");
    private readonly IDataProtector streams = protection.CreateProtector("Marb.Media.Stream.v1");
    private readonly IDataProtector cursors = protection.CreateProtector("Marb.Media.Cursor.v1");
    private static string Id(Guid id) => id.ToString("N");
    private static string UserQuery(JellyfinAccount a) => "userId=" + Id(a.UserId);
    private static MarbException Missing() => new(404, "media_not_found", "Media was not found.");
    private static MarbException Invalid(string code, string message) => new(400, code, message);
    private static string? Text(string? value, int max) => value is null ? null :
        value.Length > max ? value[..max] : value;
    private static string Route(string token) => "/api/v1/media/streams/" + token;
    private string Protect<T>(IDataProtector p, T value) => p.Protect(JsonSerializer.Serialize(value));
    private static T Open<T>(IDataProtector p, string token) where T : class
    {
        if (token.Length is < 16 or > 16_384) throw Missing();
        try { return JsonSerializer.Deserialize<T>(p.Unprotect(token)) ?? throw Missing(); }
        catch (Exception e) when (e is CryptographicException or JsonException) { throw Missing(); }
    }
    private async Task<Principal> PrincipalAsync(CancellationToken ct)
    {
        var p = await identity.GetAsync(ct);
        if (p is null || !p.IsValid) throw new MarbException(401, "unauthenticated", "A Marb session is required.");
        return p;
    }
    private static OwnerScope Scope(Principal p, ScopeKind kind) => new(p.HouseholdId, kind,
        kind == ScopeKind.PrivateUser ? p.UserId : p.HouseholdId);
    private async Task AuthorizeAsync(Principal p, ScopeKind kind, string operation, CancellationToken ct)
    {
        if (kind is not (ScopeKind.PrivateUser or ScopeKind.HouseholdLibrary) ||
            !await auth.AuthorizeAsync(p, Scope(p, kind), operation, null, ct))
            throw new MarbException(403, "media_forbidden", "Media access is not permitted.");
    }
    private async Task<JItem[]> ViewsAsync(JellyfinAccount a, CancellationToken ct) =>
        (await jellyfin.JsonAsync<JList>("UserViews?" + UserQuery(a) + "&includeExternalContent=false", a, ct)).Items ?? [];

    public async Task<IReadOnlyList<MediaLibrary>> LibrariesAsync(CancellationToken ct)
    {
        var p = await PrincipalAsync(ct);
        var a = await jellyfin.AccountAsync(p, credentials, ct);
        var list = new List<MediaLibrary>();
        foreach (var view in await ViewsAsync(a, ct))
        {
            if (!a.Libraries.TryGetValue(view.Id, out var kind) ||
                kind is not (ScopeKind.PrivateUser or ScopeKind.HouseholdLibrary) ||
                !await auth.AuthorizeAsync(p, Scope(p, kind), "media.read", null, ct))
                continue;
            var reference = new ItemRef(p.UserId, p.HouseholdId, view.Id, Guid.Empty, kind,
                DateTimeOffset.UtcNow.AddDays(7), a.UserId, a.ServerId);
            list.Add(new(Protect(references, reference), Text(view.Name, 512) ?? "Media", kind.ToString()));
        }
        return list;
    }

    private async Task<(Principal Principal, JellyfinAccount Account)> ValidateAsync(ItemRef r,
        string operation, CancellationToken ct)
    {
        var p = await PrincipalAsync(ct);
        if (r.User != p.UserId || r.Household != p.HouseholdId || r.Expires <= DateTimeOffset.UtcNow ||
            r.Library == Guid.Empty) throw Missing();
        await AuthorizeAsync(p, r.Kind, operation, ct);
        var a = await jellyfin.AccountAsync(p, credentials, ct);
        if (a.UserId != r.ProviderUser || a.ServerId != r.ProviderServer ||
            !a.Libraries.TryGetValue(r.Library, out var kind) || kind != r.Kind ||
            !(await ViewsAsync(a, ct)).Any(x => x.Id == r.Library)) throw Missing();
        if (r.Item != Guid.Empty)
        {
            // A current per-user item lookup plus ancestry check prevents replay
            // after library moves/revocation; never trust a historical handle alone.
            var ancestors = await jellyfin.JsonAsync<JItem[]>("Items/" + Id(r.Item) + "/Ancestors?" + UserQuery(a), a, ct);
            if (!ancestors.Any(x => x.Id == r.Library)) throw Missing();
        }
        return (p, a);
    }

    public async Task<Page<MediaItem>> ItemsAsync(string library, string? cursor, int limit,
        CancellationToken ct)
    {
        if (limit is < 1 or > 100) throw Invalid("invalid_limit", "Limit must be 1–100.");
        var r = Open<ItemRef>(references, library);
        if (r.Item != Guid.Empty) throw Missing();
        var (_, a) = await ValidateAsync(r, "media.read", ct);
        var offset = 0;
        if (cursor is not null)
        {
            var c = Open<CursorRef>(cursors, cursor);
            if (c.Library != r || c.Offset < 0 || c.Offset > 1_000_000)
                throw Invalid("invalid_cursor", "Invalid library cursor.");
            offset = c.Offset;
        }
        var path = "Items?" + UserQuery(a) + "&parentId=" + Id(r.Library) +
            "&recursive=true&includeItemTypes=Movie,Episode,Video,Audio,MusicVideo" +
            "&locationTypes=FileSystem&fields=Overview&enableImages=false&enableUserData=true" +
            "&sortBy=SortName,DateCreated&sortOrder=Ascending&startIndex=" + offset + "&limit=" + limit;
        var result = await jellyfin.JsonAsync<JList>(path, a, ct);
        var items = (result.Items ?? []).Take(limit).Where(x => x.Id != Guid.Empty)
            .Select(x => Map(x, r with { Item = x.Id })).ToArray();
        var next = offset + (result.Items?.Length ?? 0);
        return new(items, next > offset && next < result.TotalRecordCount && next <= 1_000_000
            ? Protect(cursors, new CursorRef(r, next)) : null);
    }

    private MediaItem Map(JItem x, ItemRef r) => new(Protect(references, r),
        Text(x.Name, 512) ?? "Untitled", Text(x.Type, 64) ?? "Unknown",
        Text(x.Overview, 8192), x.ProductionYear, x.RunTimeTicks, Math.Max(0, x.UserData?.PlaybackPositionTicks ?? 0));

    private async Task<JItem> ItemAsync(ItemRef r, JellyfinAccount a, CancellationToken ct)
    {
        if (r.Item == Guid.Empty) throw Missing();
        var list = await jellyfin.JsonAsync<JList>("Items?" + UserQuery(a) + "&ids=" + Id(r.Item) +
            "&fields=Overview&enableImages=false&enableUserData=true&locationTypes=FileSystem", a, ct);
        return list.Items?.SingleOrDefault(x => x.Id == r.Item &&
            x.Type is "Movie" or "Episode" or "Video" or "Audio" or "MusicVideo") ?? throw Missing();
    }

    public async Task<MediaItem> DetailsAsync(string item, CancellationToken ct)
    {
        var r = Open<ItemRef>(references, item);
        var (_, a) = await ValidateAsync(r, "media.read", ct);
        return Map(await ItemAsync(r, a, ct), r);
    }

    public async Task<PlaybackPlan> PlaybackAsync(string item, PlaybackRequest request, CancellationToken ct)
    {
        if (request.MaxBitrate is < 128_000 or > 80_000_000 || request.StartTicks < 0 ||
            request.AudioIndex is < 0 or > 4096 || request.SubtitleIndex is < -1 or > 4096)
            throw Invalid("invalid_playback", "Invalid bitrate, position or track selection.");
        var r = Open<ItemRef>(references, item);
        var (p, a) = await ValidateAsync(r, "media.playback", ct);
        var metadata = await ItemAsync(r, a, ct);
        if (metadata.RunTimeTicks is long duration && request.StartTicks > duration)
            throw Invalid("invalid_position", "Position is outside the media duration.");
        var audio = metadata.Type == "Audio";
        var allowHls = request.Hls && !audio && options.CurrentValue.EnableHlsTranscoding;
        var preferDirect = request.AudioIndex is null && !request.PreferHls;
        var profile = new
        {
            Name = "Marb conservative H264/AAC",
            MaxStreamingBitrate = request.MaxBitrate, MaxStaticBitrate = request.MaxBitrate,
            DirectPlayProfiles = new object[] {
                new { Container = "mp4,m4v", Type = "Video", VideoCodec = "h264", AudioCodec = "aac" },
                new { Container = "mp3", Type = "Audio", AudioCodec = "mp3" },
                new { Container = "flac", Type = "Audio", AudioCodec = "flac" },
                new { Container = "wav", Type = "Audio", AudioCodec = "pcm_s16le" }
            },
            TranscodingProfiles = allowHls ? new object[] {
                new { Container = "ts", Type = "Video", VideoCodec = "h264", AudioCodec = "aac",
                    Protocol = "hls", Context = "Streaming", MaxAudioChannels = "2", MinSegments = 1,
                    SegmentLength = 6, EnableSubtitlesInManifest = false }
            } : [],
            SubtitleProfiles = new[] { new { Format = "vtt", Method = "External" },
                new { Format = "srt", Method = "External" } }
        };
        var playback = await jellyfin.JsonAsync<JPlayback>("Items/" + Id(r.Item) + "/PlaybackInfo", a, ct,
            new { UserId = a.UserId, MaxStreamingBitrate = request.MaxBitrate, StartTimeTicks = request.StartTicks,
                AudioStreamIndex = request.AudioIndex, SubtitleStreamIndex = request.SubtitleIndex,
                DeviceProfile = profile, EnableDirectPlay = preferDirect, EnableDirectStream = false,
                EnableTranscoding = allowHls, AutoOpenLiveStream = false });
        if (playback.ErrorCode is not null)
            throw new MarbException(415, "media_no_playback", "No compatible media source was negotiated.");
        // Only file-backed, GUID-addressed sources; no Live TV/remote streams.
        var sources = (playback.MediaSources ?? []).Where(x => x.Protocol == "File" &&
            !x.RequiresOpening && Guid.TryParse(x.Id, out _)).ToArray();
        var source = sources.FirstOrDefault(x => preferDirect && x.SupportsDirectPlay) ??
            sources.FirstOrDefault(x => allowHls && x.SupportsTranscoding && !string.IsNullOrEmpty(x.TranscodingUrl)) ??
            throw new MarbException(415, "media_no_playback", "No compatible media source was negotiated.");
        var tracks = source.MediaStreams ?? [];
        if (request.AudioIndex is int ai && !tracks.Any(t => t.Type == "Audio" && t.Index == ai))
            throw Invalid("invalid_track", "Audio track is not available.");
        if (request.SubtitleIndex is int si && si >= 0 &&
            !tracks.Any(t => t.Type == "Subtitle" && t.Index == si && t.IsTextSubtitleStream))
            throw Invalid("unsupported_subtitle", "Only text subtitles are supported in this profile.");
        var direct = preferDirect && source.SupportsDirectPlay;
        string mode = direct ? "direct" : "hls";
        string path;
        if (direct)
        {
            var kind = audio ? "Audio" : "Videos";
            path = kind + "/" + Id(r.Item) + "/stream?static=true&mediaSourceId=" +
                Id(Guid.Parse(source.Id!));
        }
        else
        {
            var policy = services.GetService(typeof(IWorkloadPolicy)) as IWorkloadPolicy;
            if (policy is null) throw new MarbException(503, "media_workload_unavailable", "Transcoding capacity is unavailable.");
            await using var permit = await policy.TryAcquireAsync("media.playback.transcode", 100, ct);
            if (permit is null) throw new MarbException(503, "media_workload_busy", "Transcoding capacity is busy.");
            path = HlsRoutes.Validate(a.Origin, a.Origin, source.TranscodingUrl!, r.Item);
            if (!new Uri(a.Origin, path).AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                throw new MarbException(502, "media_hls_route_invalid", "Provider did not negotiate an HLS playlist.");
        }
        var expires = DateTimeOffset.UtcNow.AddHours(4);
        if (expires > r.Expires) expires = r.Expires;
        string Sign(string url, string m) => Route(Protect(streams, new StreamRef(r, p.SessionId, url, m, expires)));
        var safeTracks = tracks.Where(t => t.Index is >= 0 and <= 4096 && t.Type is "Audio" or "Subtitle" or "Video")
            .Take(128).Select(t => new MediaTrack(t.Index, t.Type!, Text(t.Codec, 64), Text(t.Language, 32),
                Text(t.DisplayTitle, 256), t.IsDefault,
                t.Type == "Subtitle" && t.IsTextSubtitleStream && !audio ?
                    Sign("Videos/" + Id(r.Item) + "/" + Id(Guid.Parse(source.Id!)) + "/Subtitles/" +
                        t.Index + "/Stream.vtt", "subtitle") : null)).ToArray();
        return new(mode, Sign(path, mode), "/api/v1/media/items/" + item + "/progress",
            direct ? null : "application/vnd.apple.mpegurl", safeTracks, request.StartTicks, metadata.RunTimeTicks);
    }

    public async Task<long> ProgressAsync(string item, ProgressRequest request, CancellationToken ct)
    {
        var r = Open<ItemRef>(references, item);
        // Resume state belongs to the requesting user even for a household title.
        var (p, a) = await ValidateAsync(r, "media.playback", ct);
        await AuthorizeAsync(p, ScopeKind.PrivateUser, "media.progress", ct);
        var metadata = await ItemAsync(r, a, ct);
        if (request.PositionTicks < 0 || (metadata.RunTimeTicks is long duration && request.PositionTicks > duration))
            throw Invalid("invalid_position", "Position is outside the media duration.");
        var data = await jellyfin.JsonAsync<JUserData>("UserItems/" + Id(r.Item) + "/UserData?" + UserQuery(a),
            a, ct, new { PlaybackPositionTicks = request.PositionTicks });
        return data.PlaybackPositionTicks;
    }

    public async Task DownloadAsync(HttpContext http, string item)
    {
        var r = Open<ItemRef>(references, item);
        var (_, a) = await ValidateAsync(r, "media.stream", http.RequestAborted);
        var metadata = await ItemAsync(r, a, http.RequestAborted);
        // File name deliberately generated, not provider path or attacker input.
        await ProxyAsync(http, a, "Items/" + Id(r.Item) + "/Download", "download", null, metadata.Type == "Audio",
            token => RevalidateStreamAsync(r, a, null, token));
    }

    public async Task StreamAsync(HttpContext http, string token)
    {
        var s = Open<StreamRef>(streams, token);
        var (p, a) = await ValidateAsync(s.Item, "media.stream", http.RequestAborted);
        if (s.Session != p.SessionId || s.Expires <= DateTimeOffset.UtcNow || s.Item.Item == Guid.Empty) throw Missing();
        IAsyncDisposable? permit = null;
        if (s.Mode == "hls")
        {
            if (!options.CurrentValue.EnableHlsTranscoding) throw new MarbException(503, "media_hls_disabled", "Transcoding is disabled.");
            var policy = services.GetService(typeof(IWorkloadPolicy)) as IWorkloadPolicy;
            permit = policy is null ? null : await policy.TryAcquireAsync("media.playback.transcode", 100, http.RequestAborted);
            if (permit is null) throw new MarbException(503, "media_workload_busy", "Transcoding capacity is busy.");
        }
        await using var held = permit;
        await ProxyAsync(http, a, s.Path, s.Mode, s, false,
            token => RevalidateStreamAsync(s.Item, a, s, token));
    }

    private async Task RevalidateStreamAsync(ItemRef item, JellyfinAccount original,
        StreamRef? stream, CancellationToken ct)
    {
        var (p, current) = await ValidateAsync(item, "media.stream", ct);
        if (stream is not null && (stream.Expires <= DateTimeOffset.UtcNow || stream.Session != p.SessionId) ||
            current.Origin != original.Origin || current.UserId != original.UserId ||
            current.ServerId != original.ServerId || current.Token != original.Token)
            throw Missing();
    }

    private async Task ProxyAsync(HttpContext http, JellyfinAccount a, string path, string mode,
        StreamRef? reference, bool audioDownload, Func<CancellationToken, Task> revalidate)
    {
        var ct = http.RequestAborted;
        var range = http.Request.Headers.Range.ToString();
        var requestedRange = MediaRange.Parse(range);
        var head = HttpMethods.IsHead(http.Request.Method);
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
        handshake.CancelAfter(TimeSpan.FromSeconds(45));
        using var response = await jellyfin.SendAsync(path, a, handshake.Token, range: range.Length == 0 ? null : range, head: head);
        if (response.Content.Headers.ContentEncoding.Any(x => !x.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw new MarbException(502, "media_content_encoding", "Provider returned encoded media.");
        MediaRange.Validate(requestedRange, response);
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        var upstreamType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        var isPlaylist = mode == "hls" && new Uri(a.Origin, path).AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            http.Response.StatusCode = 416;
            if (response.Content.Headers.ContentRange is { } unsatisfied)
                http.Response.Headers.ContentRange = unsatisfied.ToString();
            return;
        }
        if (isPlaylist)
        {
            if (range.Length != 0 || response.StatusCode != HttpStatusCode.OK)
                throw Invalid("invalid_range", "Playlist byte ranges are not supported.");
            http.Response.ContentType = "application/vnd.apple.mpegurl";
            if (head) return;
            using var playlistTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            playlistTimeout.CancelAfter(TimeSpan.FromSeconds(30));
            await using var playlistStream = await response.Content.ReadAsStreamAsync(playlistTimeout.Token);
            var bytes = await JellyfinClient.ReadLimitedAsync(playlistStream, 2 * 1024 * 1024, playlistTimeout.Token);
            var current = new Uri(a.Origin, path);
            var s = reference!;
            var text = HlsRoutes.Rewrite(Encoding.UTF8.GetString(bytes), value =>
            {
                var child = HlsRoutes.Validate(a.Origin, current, value, s.Item.Item);
                return Route(Protect(streams, s with { Path = child }));
            });
            await http.Response.WriteAsync(text, ct);
            return;
        }
        if (mode == "subtitle")
        {
            // Do not relay arbitrary HTML or provider error content as a web origin.
            if (!upstreamType.Equals("text/vtt", StringComparison.OrdinalIgnoreCase))
                throw new MarbException(502, "media_subtitle_type", "Provider did not return WebVTT.");
        }
        else if (!upstreamType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) &&
            !upstreamType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) &&
            upstreamType is not ("application/octet-stream" or "application/mp4"))
            throw new MarbException(502, "media_content_type", "Provider returned an unsupported media type.");
        http.Response.StatusCode = (int)response.StatusCode;
        http.Response.ContentType = upstreamType;
        http.Response.ContentLength = response.Content.Headers.ContentLength;
        if (response.Content.Headers.ContentRange is { } cr) http.Response.Headers.ContentRange = cr.ToString();
        if (response.Headers.AcceptRanges.Contains("bytes")) http.Response.Headers.AcceptRanges = "bytes";
        if (mode == "download")
            http.Response.Headers.ContentDisposition = "attachment; filename=\"" +
                (audioDownload ? "audio" : "video") + MediaRange.SafeExtension(upstreamType) + "\"";
        if (head) return;
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            // Bounded memory; a slow/stalled source cannot hold an upstream read forever.
            long sent = 0;
            var sinceCheck = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idle.CancelAfter(TimeSpan.FromSeconds(30));
                var n = await body.ReadAsync(buffer.AsMemory(0, 128 * 1024), idle.Token);
                if (n == 0) break;
                if (sinceCheck.Elapsed >= TimeSpan.FromSeconds(15))
                {
                    await revalidate(idle.Token);
                    sinceCheck.Restart();
                }
                if (response.Content.Headers.ContentLength is long length && n > length - sent)
                    throw new IOException("Provider exceeded declared size.");
                await http.Response.Body.WriteAsync(buffer.AsMemory(0, n), idle.Token);
                sent += n;
            }
            if (response.Content.Headers.ContentLength is long expected && sent != expected)
                throw new IOException("Provider returned incomplete media.");
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or HttpRequestException or MarbException)
        {
            if (http.Response.HasStarted) http.Abort();
            else throw;
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }
}
