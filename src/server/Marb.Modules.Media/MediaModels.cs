using Marb.Contracts;

namespace Marb.Modules.Media;

public sealed class MediaOptions
{
    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "";
    // Explicitly bind the provider instance before sending any user credential.
    public Guid ExpectedServerId { get; set; }
    // Must be a verified deployment of the pinned upstream version.
    public bool EnableHlsTranscoding { get; set; }
    public Dictionary<string, JellyfinLibraryBinding> Accounts { get; set; } = new();
    public Uri? Origin => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 &&
        uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : null;
}
public sealed class JellyfinLibraryBinding
{
    public Guid HouseholdId { get; set; }
    public Guid UserId { get; set; }
    // Library provider GUID -> scope, maintained by a trusted operator/provisioner.
    public Dictionary<Guid, ScopeKind> Libraries { get; set; } = new();
}
internal sealed record JellyfinAccount(Guid UserId, string Token, Dictionary<Guid, ScopeKind> Libraries,
    Uri Origin, Guid ServerId)
{
    public override string ToString() => "[REDACTED Jellyfin account]";
}
public sealed record MediaLibrary(string Id, string Name, string Scope);
public sealed record MediaItem(string Id, string Name, string Type, string? Overview, int? Year,
    long? DurationTicks, long ResumeTicks);
public sealed record MediaTrack(int Index, string Type, string? Codec, string? Language,
    string? Name, bool IsDefault, string? SubtitleUrl);
public sealed record PlaybackRequest(int MaxBitrate = 12_000_000, long StartTicks = 0,
    int? AudioIndex = null, int? SubtitleIndex = null, bool Hls = true, bool PreferHls = false);
public sealed record PlaybackPlan(string Mode, string Url, string ProgressUrl, string? ContentType,
    IReadOnlyList<MediaTrack> Tracks, long StartTicks, long? DurationTicks);
public sealed record ProgressRequest(long PositionTicks);

internal sealed record ItemRef(Guid User, Guid Household, Guid Library, Guid Item,
    ScopeKind Kind, DateTimeOffset Expires, Guid ProviderUser, Guid ProviderServer);
internal sealed record CursorRef(ItemRef Library, int Offset);
internal sealed record StreamRef(ItemRef Item, Guid Session, string Path, string Mode,
    DateTimeOffset Expires);
internal sealed record JUser(Guid Id, JPolicy? Policy);
internal sealed record JPolicy(bool IsAdministrator, bool IsDisabled);
internal sealed record JSystem(string? Version, string? Id, bool? StartupWizardCompleted);
internal sealed record JList(JItem[]? Items, int TotalRecordCount);
internal sealed record JItem(Guid Id, string? Name, string? Type, string? Overview, int? ProductionYear,
    long? RunTimeTicks, JUserData? UserData);
internal sealed record JUserData(long PlaybackPositionTicks);
internal sealed record JPlayback(JSource[]? MediaSources, string? PlaySessionId, string? ErrorCode);
internal sealed record JSource(string? Id, string? Protocol, string? Container, bool SupportsDirectPlay,
    bool SupportsTranscoding, string? TranscodingUrl, JTrack[]? MediaStreams, bool RequiresOpening);
internal sealed record JTrack(int Index, string? Type, string? Codec, string? Language,
    string? DisplayTitle, bool IsDefault, bool IsTextSubtitleStream);
