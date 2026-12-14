using System.Text.Json;
using System.Text.Json.Serialization;

namespace Marb.Host.Shared;

// OS-side seam only; gateway authorization and public DTOs remain in Marb.Contracts.
public enum ProfileMode { Auto, Balanced, Gaming, Paused }
public enum WorkloadKind { DirectPlay, EssentialUpload, CpuBackground, GpuBackground, DiskBackground, Transcode }
public enum ComponentState { Starting, Healthy, Degraded, Unavailable }
public sealed record DiskStatus(bool Available, long? FreeBytes, long? TotalBytes, bool LowSpace);
public sealed record ComponentStatus(string Id, ComponentState State, bool Required, string? Reason);
public sealed record PolicySnapshot(ProfileMode Requested, ProfileMode Effective, bool GameDetected,
    bool DetectionAvailable, bool DiskWritable, int BackgroundConcurrency, DateTimeOffset ObservedAt)
{
    public bool Allows(WorkloadKind kind) => kind switch
    {
        WorkloadKind.DirectPlay => true,
        WorkloadKind.EssentialUpload => DiskWritable,
        WorkloadKind.CpuBackground or WorkloadKind.GpuBackground or WorkloadKind.DiskBackground
            or WorkloadKind.Transcode => DiskWritable && Effective == ProfileMode.Balanced,
        _ => false
    };
}
public sealed record HostSnapshot(DateTimeOffset ObservedAt, bool Initialized, bool Ready,
    DiskStatus Disk, PolicySnapshot Policy, IReadOnlyList<ComponentStatus> Components);
public sealed record HostRequest(int Version, string Operation, ProfileMode? Mode = null);
public sealed record HostReply(int Version, bool Ok, string? ErrorCode, HostSnapshot? Status);
public interface IHostPlatform
{
    ValueTask<HostSnapshot> GetStatusAsync(CancellationToken cancellationToken);
    ValueTask<HostSnapshot> SetProfileAsync(ProfileMode mode, CancellationToken cancellationToken);
    ValueTask RequestRecoveryAsync(CancellationToken cancellationToken);
}
public static class HostWire
{
    public const int Version = 1;
    public const string WindowsServiceName = "MarbHost";
    public const string PipeName = "Marb.Host.Control.v1";
    public const int MaximumMessageBytes = 32768;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };
}
