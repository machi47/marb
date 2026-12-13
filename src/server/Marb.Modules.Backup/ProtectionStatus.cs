using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;

namespace Marb.Modules.Backup;

public enum ProtectionKind { Backup, Replication }

// Deliberately no repository/snapshot IDs, host paths, usernames or credentials.
public sealed record ProtectionReport(string State, DateTimeOffset? UpdatedAt,
    DateTimeOffset? LastVerifiedAt, DateTimeOffset? CapturedAt, bool IsStale, string? Reason);

public sealed record ProtectionOptions(Guid HouseholdId, Guid ServerId, string? StatusDirectory,
    TimeSpan Freshness, TimeSpan MaxRun)
{
    public bool Enabled => HouseholdId != Guid.Empty && ServerId != Guid.Empty && StatusDirectory is not null;
    public static ProtectionOptions Load(IConfiguration configuration)
    {
        // Use the same canonical server identity pin as the runtime-only gateway.
        // The legacy root section remains supported for existing installations, but
        // never mix two sections or accept a second, conflicting server identity.
        var disabled = new ProtectionOptions(Guid.Empty, Guid.Empty, null, TimeSpan.Zero, TimeSpan.Zero);
        var legacy = configuration.GetSection("Protection");
        var current = configuration.GetSection("Marb:Protection");
        if (legacy.Exists() && current.Exists()) return disabled;
        var c = current.Exists() ? current : legacy;
        var expected = configuration["Marb:Database:ExpectedServerId"];
        var runtimeOnly = configuration["Marb:Database:RuntimeOnly"];
        if (runtimeOnly is not null && !bool.TryParse(runtimeOnly, out _)) return disabled;
        Guid server;
        if (expected is not null)
        {
            if (!Guid.TryParseExact(expected, "D", out server) || server == Guid.Empty) return disabled;
            if (c["ServerId"] is string configured &&
                (!Guid.TryParseExact(configured, "D", out var explicitServer) || explicitServer != server)) return disabled;
        }
        else
        {
            if (bool.TryParse(runtimeOnly, out var isRuntimeOnly) && isRuntimeOnly) return disabled;
            if (!Guid.TryParseExact(c["ServerId"], "D", out server) || server == Guid.Empty) return disabled;
        }
        if (!Guid.TryParse(c["HouseholdId"], out var household) || household == Guid.Empty ||
            !int.TryParse(c["FreshnessMinutes"], out var freshness) || freshness is < 15 or > 20160 ||
            !int.TryParse(c["MaxRunMinutes"], out var maxRun) || maxRun is < 1 or > 1440)
            return disabled;
        var directory = c["StatusDirectory"];
        try
        {
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) ||
                !string.Equals(Path.GetFullPath(directory), directory, StringComparison.Ordinal))
                directory = null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { directory = null; }
        return new(household, server, directory, TimeSpan.FromMinutes(freshness), TimeSpan.FromMinutes(maxRun));
    }
}

public interface IProtectionStatusSource
{
    ValueTask<ProtectionReport> ReadAsync(ProtectionKind kind, CancellationToken cancellationToken);
}

// Source format v1 is the sanitized host projection, not a generic arbitrary-path reader.
// Host must provision a separate immutable-to-gateway, read-only status directory.
public sealed class FileProtectionStatusSource(ProtectionOptions options, TimeProvider clock) : IProtectionStatusSource
{
    private const int MaximumBytes = 16 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };
    private static readonly HashSet<string> SafeReasons = new(StringComparer.Ordinal)
    {
        "host_status_not_reported", "cancelled", "deadline_exceeded", "operation_failed", "operation_in_progress",
        "repository_disk_unproven", "source_disk_unproven", "same_physical_disk", "repository_overlaps_source",
        "insufficient_capacity", "capacity_unavailable", "repository_identity_mismatch", "repository_id_required",
        "unsupported_restic_version", "restic_launch_failed", "restic_output_limit", "restic_exit_1", "restic_exit_3",
        "restic_exit_10", "restic_exit_11", "restic_exit_12", "manifest_mismatch", "restored_manifest_mismatch",
        "capture_changed_during_backup", "capture_server_mismatch", "fresh_capture_required", "ambiguous_capture_snapshots",
        "ambiguous_peer_snapshot", "peer_password_reused", "independent_peer_identity_required", "invalid_peer_credentials"
    };
    private sealed record Wire(int Format, string? ServerId, string? State, DateTimeOffset UpdatedAt,
        DateTimeOffset? LastVerifiedAt, DateTimeOffset? CapturedAt, string? ErrorCode);

    private static ProtectionReport Unavailable(string reason) => new("unavailable", null, null, null, true, reason);

    public async ValueTask<ProtectionReport> ReadAsync(ProtectionKind kind, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!options.Enabled) return Unavailable("host_status_not_configured");
        var file = kind switch
        {
            ProtectionKind.Backup => "status.json",
            ProtectionKind.Replication => "replication-status.json",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        try
        {
            var directory = options.StatusDirectory!;
            for (DirectoryInfo? cursor = new(directory); cursor is not null; cursor = cursor.Parent)
                if ((cursor.Attributes & FileAttributes.ReparsePoint) != 0) return Unavailable("host_status_invalid");
            var path = Path.Combine(directory, file);
            var info = new FileInfo(path);
            if (!info.Exists) return Unavailable("host_status_not_reported");
            if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
                info.Length is <= 0 or > MaximumBytes) return Unavailable("host_status_invalid");
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 4096, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length is <= 0 or > MaximumBytes) return Unavailable("host_status_invalid");
            var buffer = new byte[MaximumBytes + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken);
                if (read == 0) break;
                total += read;
            }
            if (total is <= 0 or > MaximumBytes) return Unavailable("host_status_invalid");
            var report = JsonSerializer.Deserialize<Wire>(buffer.AsSpan(0, total), Json);
            return Evaluate(report, clock.GetUtcNow());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        { return Unavailable("host_status_unavailable"); }
    }

    private ProtectionReport Evaluate(Wire? s, DateTimeOffset now)
    {
        if (s is null || s.Format != 1 || !Guid.TryParseExact(s.ServerId, "D", out var server) ||
            server != options.ServerId || s.State is not ("running" or "failed" or "verified-export") ||
            s.UpdatedAt == default || s.UpdatedAt > now.AddMinutes(5) ||
            (s.LastVerifiedAt is null) != (s.CapturedAt is null) ||
            s.LastVerifiedAt > s.UpdatedAt || s.CapturedAt > s.LastVerifiedAt?.AddMinutes(5) ||
            (s.State == "verified-export" && (s.LastVerifiedAt is null || s.ErrorCode is not null)))
            return Unavailable("host_status_invalid");
        if (s.ErrorCode == "host_status_not_reported" && s.State == "failed" && s.LastVerifiedAt is null) return Unavailable("host_status_not_reported");
        var stale = s.CapturedAt is null || now - s.CapturedAt.Value > options.Freshness;
        var abandonedRun = s.State == "running" && now - s.UpdatedAt > options.MaxRun.Add(TimeSpan.FromMinutes(5));
        var state = abandonedRun || (s.State == "verified-export" && stale) ? "stale" : s.State;
        var reason = abandonedRun ? "operation_status_stale" : state == "stale" ? "capture_stale" :
            s.State == "failed" ? (s.ErrorCode is not null && SafeReasons.Contains(s.ErrorCode) ? s.ErrorCode : "operation_failed") : null;
        return new(state, s.UpdatedAt.ToUniversalTime(), s.LastVerifiedAt?.ToUniversalTime(),
            s.CapturedAt?.ToUniversalTime(), stale || abandonedRun, reason);
    }
}
