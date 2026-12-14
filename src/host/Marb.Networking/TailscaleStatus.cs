using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Marb.Modules.Networking;

namespace Marb.Networking;

public enum TailnetState { Disabled, Unavailable, UnsupportedVersion, NeedsLogin, NeedsApproval, Stopped, Starting, Running, Degraded }
public enum PeerPath { Unknown, Direct, DerpRelay, PeerRelay }
public sealed record TailnetSummary(TailnetState State, string? MagicDnsName, bool MagicDnsEnabled,
    bool HttpsAvailable, int DirectPeers, int DerpPeers, int PeerRelayPeers, int UnknownPeers)
{
    public PeerPath ObservedPeerPath { get; init; }
    public override string ToString() => $"TailnetSummary {State}"; // no local DNS names in diagnostics logs
}

public static class TailscaleStatus
{
    public const string PinnedVersion = "1.106.4";
    public const int MaxOutputChars = 1_048_576;
    private static string? String(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Flag(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;
    private static JsonElement Property(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) ? v : default;
    public static TailnetSummary Empty(TailnetState state) => new(state, null, false, false, 0, 0, 0, 0);

    public static TailnetSummary Parse(string text, IPAddress? transportPeer = null)
    {
        if (text.Length > MaxOutputChars) return Empty(TailnetState.Unavailable);
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
            var e = doc.RootElement;
            var version = String(e, "Version");
            if (version is null || (version != PinnedVersion &&
                !version.StartsWith(PinnedVersion + "-", StringComparison.Ordinal)))
                return Empty(TailnetState.UnsupportedVersion);
            var state = String(e, "BackendState") switch
            {
                "Running" => TailnetState.Running,
                "NeedsLogin" => TailnetState.NeedsLogin,
                "NeedsMachineAuth" => TailnetState.NeedsApproval,
                "Stopped" => TailnetState.Stopped,
                "Starting" => TailnetState.Starting,
                _ => TailnetState.Unavailable
            };
            if (state != TailnetState.Running) return Empty(state);
            var health = Property(e, "Health");
            if (health.ValueKind == JsonValueKind.Array && health.GetArrayLength() > 0) state = TailnetState.Degraded;
            var dns = String(Property(e, "Self"), "DNSName")?.TrimEnd('.').ToLowerInvariant();
            if (dns is null || dns.Length > 253 || !dns.EndsWith(".ts.net", StringComparison.Ordinal) ||
                Uri.CheckHostName(dns) != UriHostNameType.Dns) dns = null;
            var domains = Property(e, "CertDomains");
            var cert = dns is not null && domains.ValueKind == JsonValueKind.Array &&
                domains.EnumerateArray().Any(d => d.ValueKind == JsonValueKind.String &&
                    string.Equals(d.GetString(), dns, StringComparison.OrdinalIgnoreCase));
            int direct = 0, derp = 0, peerRelay = 0, unknown = 0, matchedPeers = 0;
            var observed = PeerPath.Unknown;
            if (transportPeer?.IsIPv4MappedToIPv6 == true) transportPeer = transportPeer.MapToIPv4();
            var peers = Property(e, "Peer");
            if (peers.ValueKind == JsonValueKind.Object)
                foreach (var p in peers.EnumerateObject())
                {
                    var path = Classify(p.Value);
                    var addresses = Property(p.Value, "TailscaleIPs");
                    if (transportPeer is not null && addresses.ValueKind == JsonValueKind.Array &&
                        addresses.EnumerateArray().Any(a => a.ValueKind == JsonValueKind.String &&
                            IPAddress.TryParse(a.GetString(), out var ip) && ip.Equals(transportPeer)))
                    { matchedPeers++; observed = path; }
                    switch (path)
                    {
                        case PeerPath.Direct: direct++; break;
                        case PeerPath.DerpRelay: derp++; break;
                        case PeerPath.PeerRelay: peerRelay++; break;
                        default: unknown++; break;
                    }
                }
            return new(state, dns, Flag(Property(e, "CurrentTailnet"), "MagicDNSEnabled"),
                cert, direct, derp, peerRelay, unknown) { ObservedPeerPath = matchedPeers == 1 ? observed : PeerPath.Unknown };
        }
        catch (JsonException) { return Empty(TailnetState.Unavailable); }
    }

    // Active is recent activity, not a bandwidth guarantee or authenticated app identity.
    public static PeerPath Classify(JsonElement peer)
    {
        if (!Flag(peer, "Active")) return PeerPath.Unknown;
        if (!string.IsNullOrEmpty(String(peer, "CurAddr"))) return PeerPath.Direct;
        if (!string.IsNullOrEmpty(String(peer, "PeerRelay"))) return PeerPath.PeerRelay;
        if (!string.IsNullOrEmpty(String(peer, "Relay"))) return PeerPath.DerpRelay;
        return PeerPath.Unknown;
    }
}

// Read-only official CLI. Executable path is trusted host configuration, not remote input.
// Never run auth/login/up, shell commands, arbitrary arguments, or log raw status JSON/stderr.
public sealed class TailscaleProbe : INetworkPathProbe
{
    private readonly string? executable;
    private readonly SemaphoreSlim gate = new(1, 1);
    public TailscaleProbe(string? executablePath)
    {
        if (executablePath is not null && !Path.IsPathFullyQualified(executablePath))
            throw new ArgumentException("Configure an absolute official CLI path.");
        executable = executablePath;
    }
    public Task<TailnetSummary> ReadAsync(CancellationToken cancellation = default) => ReadAsync(null, cancellation);

    public async ValueTask<NetworkPathSnapshot> InspectAsync(IPAddress? transportPeer, CancellationToken cancellation)
    {
        var summary = await ReadAsync(transportPeer, cancellation);
        var path = summary.ObservedPeerPath switch
        {
            PeerPath.Direct => "direct", PeerPath.DerpRelay => "derp_relay", PeerPath.PeerRelay => "peer_relay", _ => "unknown"
        };
        return new(path, summary.State.ToString().ToLowerInvariant(), DateTimeOffset.UtcNow);
    }
    private async Task<TailnetSummary> ReadAsync(IPAddress? transportPeer, CancellationToken cancellation)
    {
        if (executable is null) return TailscaleStatus.Empty(TailnetState.Disabled);
        if (!await gate.WaitAsync(0, cancellation)) return TailscaleStatus.Empty(TailnetState.Unavailable);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        Process? process = null;
        try
        {
            var info = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            info.ArgumentList.Add("status");
            info.ArgumentList.Add("--json");
            process = Process.Start(info);
            if (process is null) return TailscaleStatus.Empty(TailnetState.Unavailable);
            var stdout = ReadBounded(process.StandardOutput, TailscaleStatus.MaxOutputChars, deadline.Token);
            var stderr = ReadBounded(process.StandardError, 16_384, deadline.Token);
            var exited = process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(stdout, stderr, exited).WaitAsync(deadline.Token);
            return process.ExitCode == 0 ? TailscaleStatus.Parse(await stdout, transportPeer) :
                TailscaleStatus.Empty(TailnetState.Unavailable);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidOperationException or Win32Exception)
        { return TailscaleStatus.Empty(TailnetState.Unavailable); }
        finally
        {
            if (process is not null)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException) { }
                process.Dispose();
            }
            gate.Release();
        }
    }

    private static async Task<string> ReadBounded(StreamReader reader, int max, CancellationToken token)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        while (true)
        {
            var n = await reader.ReadAsync(buffer.AsMemory(), token);
            if (n == 0) return sb.ToString();
            if (sb.Length + n > max) throw new IOException("CLI output exceeded limit.");
            sb.Append(buffer, 0, n);
        }
    }
}
