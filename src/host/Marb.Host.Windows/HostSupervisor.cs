using System.Diagnostics;
using System.ServiceProcess;
using System.Text.Json;
using Marb.Host.Shared;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Marb.Host.Windows;

public sealed class HostSupervisor : BackgroundService, IHostPlatform
{
    private readonly HostConfiguration config;
    private readonly ILogger<HostSupervisor> log;
    private readonly ProfileEvaluator evaluator;
    private readonly TimeProvider clock;
    private readonly HttpClient http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(2)
    }) { Timeout = TimeSpan.FromSeconds(4) };
    private readonly Dictionary<string, HttpClient> pinnedProbes = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly SemaphoreSlim mutation = new(1, 1);
    private readonly Dictionary<string, RecoveryState> recovery;
    private readonly HashSet<string> games;
    private HostSnapshot snapshot;
    private ProfileMode mode;
    private int recoverRequested;
    private sealed class RecoveryState { public int Attempts; public long? LastAttempt; }

    public HostSupervisor(HostConfiguration config, TimeProvider clock, ILogger<HostSupervisor> log)
    {
        this.config = config; this.clock = clock; this.log = log;
        evaluator = new(clock, TimeSpan.FromSeconds(60), config.BalancedConcurrency);
        recovery = config.NativeServices.ToDictionary(s => s.Id, _ => new RecoveryState());
        games = config.GameProcessNames.Select(n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var probe in config.HealthProbes.Where(p => p.CertificateSha256 is not null))
        {
            var fingerprint = probe.CertificateSha256!;
            pinnedProbes.Add(probe.Id, new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                ServerCertificateCustomValidationCallback = (request, certificate, _, _) =>
                    certificate is not null && request.RequestUri is Uri uri &&
                    IngressLeafValidation.MatchesPinnedLeaf(certificate, fingerprint, uri.IdnHost, clock)
            }) { Timeout = TimeSpan.FromSeconds(4) });
        }
        mode = ReadMode();
        snapshot = new(clock.GetUtcNow(), false, false, new(false, null, null, true),
            evaluator.Evaluate(mode, false, false, false), []);
    }
    private ProfileMode ReadMode()
    {
        var path = Path.Combine(HostConfiguration.StateRoot, "profile.json");
        if (!File.Exists(path)) return ProfileMode.Auto;
        try
        {
            if (new FileInfo(path).Length > 128) throw new InvalidDataException();
            return JsonSerializer.Deserialize<ProfileMode>(File.ReadAllBytes(path), HostWire.Json);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            log.LogWarning("Profile state invalid; defaulting to Gaming.");
            return ProfileMode.Gaming;
        }
    }
    public ValueTask<HostSnapshot> GetStatusAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var current = Volatile.Read(ref snapshot);
        var age = clock.GetUtcNow() - current.ObservedAt;
        if (age < TimeSpan.FromSeconds(-5) || age > TimeSpan.FromSeconds(30))
            current = current with { Ready = false, Policy = current.Policy with
                { DiskWritable = false, BackgroundConcurrency = 0 } };
        return ValueTask.FromResult(current);
    }
    public async ValueTask<HostSnapshot> SetProfileAsync(ProfileMode requested, CancellationToken ct)
    {
        if (!Enum.IsDefined(requested)) throw new ArgumentOutOfRangeException(nameof(requested));
        await mutation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Persist before publishing. A temp file in the same restricted directory gives atomic replacement.
            var path = Path.Combine(HostConfiguration.StateRoot, "profile.json");
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    await JsonSerializer.SerializeAsync(stream, requested, HostWire.Json, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, path, overwrite: true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            mode = requested;
            var current = Volatile.Read(ref snapshot);
            // Re-evaluate before returning so a successful override is observable immediately.
            var (game, available) = DetectGames();
            var age = clock.GetUtcNow() - current.ObservedAt;
            var fresh = current.Initialized && age >= TimeSpan.FromSeconds(-5) && age <= TimeSpan.FromSeconds(30);
            var next = current with { Ready = fresh && current.Ready, Policy = evaluator.Evaluate(mode, game, available,
                fresh && current.Disk.Available && !current.Disk.LowSpace) };
            Volatile.Write(ref snapshot, next);
            log.LogInformation("Host profile changed to {Profile}", requested);
            Signal();
            return next;
        }
        finally { mutation.Release(); }
    }
    public ValueTask RequestRecoveryAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Exchange(ref recoverRequested, 1);
        Signal();
        return ValueTask.CompletedTask;
    }
    private void Signal() { try { wake.Release(); } catch (SemaphoreFullException) { } }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (Interlocked.Exchange(ref recoverRequested, 0) != 0)
                    foreach (var state in recovery.Values) { state.Attempts = 0; state.LastAttempt = null; }
                var disk = ReadDisk();
                var native = config.NativeServices.Select(s => MonitorNativeAsync(s, disk.Available, stoppingToken));
                var probes = config.HealthProbes.Select(p => ProbeAsync(p.Id, p.Uri, p.Required, stoppingToken));
                var results = (await Task.WhenAll(native.Concat(probes)).ConfigureAwait(false)).ToList();
                if (config.WslEnabled) results.Add(ReadWslHeartbeat());
                // A process state/heartbeat alone is not a product readiness check.
                bool hasRequiredProbe = config.HealthProbes.Any(p => p.Required) ||
                    config.NativeServices.Any(s => s.Required && s.HealthUri is not null);
                bool ready = disk.Available && !disk.LowSpace && hasRequiredProbe &&
                    results.Where(s => s.Required).All(s => s.State == ComponentState.Healthy);
                var (game, available) = DetectGames();
                await mutation.WaitAsync(stoppingToken).ConfigureAwait(false);
                try
                {
                    var next = new HostSnapshot(clock.GetUtcNow(), true, ready, disk,
                        evaluator.Evaluate(mode, game, available, disk.Available && !disk.LowSpace), results.AsReadOnly());
                    var old = Volatile.Read(ref snapshot);
                    Volatile.Write(ref snapshot, next);
                    if (!old.Initialized || old.Ready != next.Ready || old.Policy.Effective != next.Policy.Effective ||
                        !old.Components.SequenceEqual(next.Components))
                        log.LogInformation("Host readiness={Ready}, profile={Profile}, healthy components={Healthy}/{Total}",
                            next.Ready, next.Policy.Effective, results.Count(r => r.State == ComponentState.Healthy), results.Count);
                }
                finally { mutation.Release(); }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogError("Host reconciliation failed: {ErrorType}", ex.GetType().Name); }
            try { await wake.WaitAsync(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
    private DiskStatus ReadDisk()
    {
        try
        {
            if (!Directory.Exists(config.DataRoot) || !File.Exists(Path.Combine(config.DataRoot, ".marb-data")) ||
                File.GetAttributes(config.DataRoot).HasFlag(FileAttributes.ReparsePoint) ||
                File.GetAttributes(Path.Combine(config.DataRoot, ".marb-data")).HasFlag(FileAttributes.ReparsePoint))
                return new(false, null, null, true);
            var drive = new DriveInfo(Path.GetPathRoot(config.DataRoot)!);
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed ||
                !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                return new(false, null, null, true);
            long free = drive.AvailableFreeSpace;
            return new(true, free, drive.TotalSize, free < config.MinimumFreeBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { return new(false, null, null, true); }
    }
    private (bool Game, bool Available) DetectGames()
    {
        // Empty allowlist cannot certify that the user is not gaming.
        if (games.Count == 0) return (false, false);
        try
        {
            var processes = Process.GetProcesses();
            bool found = false, available = true;
            try
            {
                foreach (var process in processes)
                {
                    try { if (games.Contains(process.ProcessName)) found = true; }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
                    { /* exited/protected process; other process names remain observable */ }
                }
            }
            finally { foreach (var process in processes) process.Dispose(); }
            return (found, available);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        { return (false, false); }
    }
    private async Task<ComponentStatus> MonitorNativeAsync(NativeService service, bool diskAvailable, CancellationToken ct)
    {
        var state = recovery[service.Id];
        try
        {
            ct.ThrowIfCancellationRequested();
            using var controller = new ServiceController(service.Name);
            var status = controller.Status;
            if (status == ServiceControllerStatus.Running)
            {
                state.Attempts = 0; state.LastAttempt = null;
                return service.HealthUri is null
                    ? new(service.Id, ComponentState.Healthy, service.Required, null)
                    : await ProbeAsync(service.Id, service.HealthUri, service.Required, ct).ConfigureAwait(false);
            }
            if (status == ServiceControllerStatus.Stopped && service.AutoStart && diskAvailable)
            {
                var delay = TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Min(state.Attempts, 6))));
                if (state.LastAttempt is null || clock.GetElapsedTime(state.LastAttempt.Value) >= delay)
                {
                    state.LastAttempt = clock.GetTimestamp(); state.Attempts++;
                    controller.Start(); // SCM transition; never block on WaitForStatus.
                    log.LogInformation("Requested recovery of component {Component}", service.Id);
                    return new(service.Id, ComponentState.Starting, service.Required, "service_start_requested");
                }
            }
            return new(service.Id, status is ServiceControllerStatus.StartPending or ServiceControllerStatus.StopPending
                ? ComponentState.Starting : ComponentState.Unavailable, service.Required, "service_not_running");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            log.LogDebug("Service {Component} unavailable: {ErrorType}", service.Id, ex.GetType().Name);
            return new(service.Id, ComponentState.Unavailable, service.Required, "scm_unavailable");
        }
    }
    private async Task<ComponentStatus> ProbeAsync(string id, string url, bool required, CancellationToken ct)
    {
        try
        {
            var client = pinnedProbes.TryGetValue(id, out var pinned) ? pinned : http;
            using var response = await client.GetAsync(HostConfiguration.ValidateProbe(url),
                HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode
                ? new(id, ComponentState.Healthy, required, null)
                : new(id, ComponentState.Degraded, required, "health_http_failure");
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        { return new(id, ComponentState.Unavailable, required, "health_unreachable"); }
    }
    private ComponentStatus ReadWslHeartbeat()
    {
        try
        {
            var path = Path.Combine(HostConfiguration.StateRoot, "wsl-status", "heartbeat.json");
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 4096 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return new("wsl", ComponentState.Unavailable, true, "wsl_heartbeat_missing");
            var beat = JsonSerializer.Deserialize<WslHeartbeat>(File.ReadAllBytes(path), HostWire.Json);
            var age = clock.GetUtcNow() - (beat?.ObservedAt ?? DateTimeOffset.MinValue);
            if (beat is null || age < TimeSpan.FromSeconds(-5) || age > TimeSpan.FromSeconds(45))
                return new("wsl", ComponentState.Unavailable, true, "wsl_heartbeat_stale");
            return beat.Healthy ? new("wsl", ComponentState.Healthy, true, null)
                : ReadWslPhase(Path.GetDirectoryName(path)!, beat.ObservedAt);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return new("wsl", ComponentState.Unavailable, true, "wsl_heartbeat_unreadable"); }
    }
    private ComponentStatus ReadWslPhase(string directory, DateTimeOffset heartbeatAt)
    {
        // Only a phase recorded in the same heartbeat transaction is usable.
        // Old retained workers have no phase file and degrade conservatively.
        try
        {
            var path = Path.Combine(directory, "phase.json");
            var info = new FileInfo(path);
            if (info.Exists && info.Length <= 4096 && !info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                var phase = JsonSerializer.Deserialize<WslPhase>(File.ReadAllBytes(path), HostWire.Json);
                if (phase is not null && phase.ObservedAt == heartbeatAt)
                    return ProjectWslPhase(phase.Phase);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return ProjectWslPhase(null);
    }
    public static ComponentStatus ProjectWslPhase(string? phase) => phase switch
    {
        "importing" => new("wsl", ComponentState.Starting, true, "wsl_importing"),
        "preparing" => new("wsl", ComponentState.Starting, true, "wsl_seed_preparing"),
        "starting" or "health-check" => new("wsl", ComponentState.Starting, true, "wsl_stack_starting"),
        "stopping" => new("wsl", ComponentState.Degraded, true, "wsl_stopping"),
        "stopped" => new("wsl", ComponentState.Unavailable, true, "wsl_stopped"),
        _ => new("wsl", ComponentState.Degraded, true, "wsl_stack_unhealthy")
    };
    private sealed record WslPhase(DateTimeOffset ObservedAt, string Phase);
    private sealed record WslHeartbeat(DateTimeOffset ObservedAt, bool Healthy);
    public override void Dispose() { foreach (var client in pinnedProbes.Values) client.Dispose(); http.Dispose(); base.Dispose(); }
}
