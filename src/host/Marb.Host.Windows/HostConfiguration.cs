using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using Marb.Host.Shared;

namespace Marb.Host.Windows;

public sealed record NativeService(string Id, string Name, bool Required = true, bool AutoStart = true,
    string? HealthUri = null);
public sealed record HealthProbe(string Id, string Uri, bool Required = true, string? CertificateSha256 = null);
public sealed class HostConfiguration
{
    public const string ServiceName = HostWire.WindowsServiceName;
    public static string StateRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Marb");
    public int SchemaVersion { get; init; } = 1;
    public string DataRoot { get; init; } = "";
    public long MinimumFreeBytes { get; init; } = 10L * 1024 * 1024 * 1024;
    public string[] GameProcessNames { get; init; } = [];
    public int BalancedConcurrency { get; init; } = 2;
    public NativeService[] NativeServices { get; init; } = [];
    public HealthProbe[] HealthProbes { get; init; } = [];
    public bool WslEnabled { get; init; }
    public string? GatewaySid { get; init; }
    public static HostConfiguration Load()
    {
        return Read(Path.Combine(StateRoot, "host.json"));
    }
    public static HostConfiguration Read(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > 65536 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Host configuration too large or a reparse point.");
        var config = JsonSerializer.Deserialize<HostConfiguration>(File.ReadAllBytes(path), HostWire.Json)
            ?? throw new InvalidDataException("Missing host configuration.");
        config.Validate();
        return config;
    }
    public void Validate()
    {
        if (SchemaVersion != 1 || MinimumFreeBytes < 0 || BalancedConcurrency is < 1 or > 8)
            throw new InvalidDataException("Invalid host configuration version or resource limits.");
        if (string.IsNullOrWhiteSpace(DataRoot) || !Path.IsPathFullyQualified(DataRoot) ||
            !Regex.IsMatch(DataRoot, @"^[A-Za-z]:\\") ||
            !string.Equals(Path.GetFullPath(DataRoot).TrimEnd('\\'), DataRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
            Path.GetPathRoot(DataRoot)!.TrimEnd('\\').Equals(DataRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Data root must be a dedicated local absolute directory.");
        if (NativeServices is null || HealthProbes is null || GameProcessNames is null ||
            NativeServices.Length > 8 || HealthProbes.Length > 12 || GameProcessNames.Length > 128)
            throw new InvalidDataException("Too many host components.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "wsl" };
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ServiceName };
        foreach (var service in NativeServices)
        {
            if (service is null || !ValidId(service.Id) || !ids.Add(service.Id) ||
                !ValidId(service.Name) || !names.Add(service.Name))
                throw new InvalidDataException("Duplicate or invalid native service.");
            if (service.HealthUri is not null) ValidateProbe(service.HealthUri);
        }
        foreach (var probe in HealthProbes)
        {
            if (probe is null || !ValidId(probe.Id) || !ids.Add(probe.Id))
                throw new InvalidDataException("Duplicate or invalid probe.");
            var uri = ValidateProbe(probe.Uri);
            if (probe.CertificateSha256 is not null &&
                (uri.Scheme != Uri.UriSchemeHttps || probe.CertificateSha256.Length != 64 ||
                 !probe.CertificateSha256.All(Uri.IsHexDigit)))
                throw new InvalidDataException("Pinned readiness probes require HTTPS and an exact SHA-256 leaf fingerprint.");
        }
        foreach (string name in GameProcessNames)
            if (name is null || !Regex.IsMatch(name, @"^[A-Za-z0-9_. -]{1,120}$"))
                throw new InvalidDataException("Invalid game process basename.");
        if (GatewaySid is not null)
        {
            var sid = new SecurityIdentifier(GatewaySid);
            // Accept only a Windows service SID, not a broad group or account.
            if (!sid.Value.StartsWith("S-1-5-80-", StringComparison.Ordinal) ||
                sid.Value == "S-1-5-80-0")
                throw new InvalidDataException("Gateway identity must be an individual service SID.");
        }
    }
    private static bool ValidId(string? value) => value is not null && Regex.IsMatch(value, @"^[A-Za-z0-9_.-]{1,80}$");
    public static Uri ValidateProbe(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host is not ("127.0.0.1" or "[::1]") ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("Health probes must use numeric loopback and no credentials or query.");
        return uri;
    }
}
