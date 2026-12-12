using Microsoft.Extensions.Options;

namespace Marb.Modules.Quotas;

public sealed class QuotaOptions
{
    // Host must establish that every managed payload/stage/derivative lives on this
    // exact mounted volume, and that provider writes cannot bypass the gateway.
    public bool Enabled {get;set;}
    public string VolumeRoot {get;set;}="";
    public long MinimumFreeBytes {get;set;}=10L*1024*1024*1024;
    public int MaxOutstandingPerScope {get;set;}=1024;
}
public interface IPhysicalSpaceProbe
{
    long? AvailableBytes();
}
public sealed class HostPhysicalSpaceProbe(IOptions<QuotaOptions> options):IPhysicalSpaceProbe
{
    public long? AvailableBytes()
    {
        var o=options.Value;
        if(!o.Enabled||o.MinimumFreeBytes<0||!Path.IsPathFullyQualified(o.VolumeRoot))return null;
        try
        {
            var wanted=Path.TrimEndingDirectorySeparator(Path.GetFullPath(o.VolumeRoot));
            var compare=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
            // Require an exact known mount root; don't accidentally measure the system
            // drive when a data volume has disappeared or failed to mount.
            var drive=DriveInfo.GetDrives().FirstOrDefault(d=>string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(d.RootDirectory.FullName)),wanted,compare));
            if(drive is null||!drive.IsReady||!Directory.Exists(o.VolumeRoot))return null;
            return drive.AvailableFreeSpace;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        { return null; }
    }
}
public sealed record ProviderUsageSnapshot(long OriginalBytes,long DerivativeBytes,long TemporaryBytes,
    DateTimeOffset ObservedAt,bool CoverageComplete);
