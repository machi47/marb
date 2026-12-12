# Lane 02 — Windows host and installer
Status: IMPLEMENTED_UNVERIFIED — native host and shared policy/IPC source; installer and WSL lifecycle in progress.
Branch: lane/02-windows; target integration/v0.1. Parent seed bab2e8a679e5b41adda58900e9521a31b8d61d56.
- src/host/Marb.Host.Shared: OS-side typed host seam, bounded length-prefixed JSON, profile hysteresis and per-worker cooperative concurrency.
- src/host/Marb.Host.Windows: .NET 10 Windows service, SCM reconciliation with backoff, numeric-loopback health probes, disk capacity, WSL heartbeat consumption, protected named pipe with fixed operations and service PID verification. No HTTP listener, no firewall changes.
- tests/windows: deterministic executable policy/framing checks, not run.
- Upstream: Microsoft.Extensions.Hosting.WindowsServices 10.0.16 (MIT, verified listing https://www.nuget.org/packages/Microsoft.Extensions.Hosting.WindowsServices/10.0.16); restore/lock and runtime build unverified.
- Core lane published IWorkloadPolicy.TryAcquireAsync(string,int,CancellationToken), no IHostController yet at d1a05fd9d05e35ed8856d04e0e4217d95384faa7. Adapter and gateway admin authorization require lane 01/08; host interface does not change public API. Lane 03 service manifests not yet published at inspection.
- Runtime evidence: Linux container has no dotnet or pwsh; git ls-remote failed DNS. GitHub connector writes only. No build/test success claimed.
- Next: protected versioned installer/uninstaller, WSL dedicated-account bootstrap/reconciliation, artifact verification and upgrade/rollback; coordinate CI and test actual Windows 11 boot/security.
