# Windows lane 02 development deployment

**Not a production release.** Build and Windows qualification pending. This is a native supervisor, not yet a complete product installer; no engine bundle, public listener, firewall changes, pairing credentials or real user files are provided.

## Native lifecycle
Run native x64 Windows PowerShell 5.1 as administrator; a non-elevated invocation fails without changing the machine. Use `Install-Marb.ps1 -Action Preflight` to enumerate fixed NTFS volumes and WSL feature state. This code requires a dedicated top-level data directory on a local fixed NTFS volume (for example `D:\MarbData`), with at least 10 GiB available for activation. Do not install into an existing user directory. Program files and the selected data root have restrictive Admin/System ACLs and ownership markers.

```powershell
.\New-MarbHostBundle.ps1 -OutputDirectory C:\MarbBuild\host-0.1.0 -Version 0.1.0
.\Install-Marb.ps1 -Action Preflight
.\Install-Marb.ps1 -Action Install -DataRoot D:\MarbData -PackageDirectory C:\MarbBuild\host-0.1.0 -ManifestSha256 <independently-trusted-sha256>
.\Install-Marb.ps1 -Action Status
```

The bundle is a self-contained win-x64 .NET publish; the manifest hashes each file. Only a separately authenticated manifest SHA is a trust anchor. No developer bundle is signed. Lane 12 must own production signing, release artifacts, dependency lock generation and verified delivery. The installer copies only manifest-listed files into an immutable version slot; checks each destination digest; rejects unsafe paths, extra files, existing unmarked roots, unexpected SCM ownership and unsupported data/config schema. It never runs payload installers or arbitrary pre/post hooks.

- Upgrade: provide the new package and digest. Old executable slot/config/data retained. If the old host reported readiness, require new readiness; optional -RequireReady forces it. First install without engine config reaches initialized, NOT ready. A durable pending journal records the old slot; restore on failed activation, and Repair recovers interrupted activation before proceeding. Rollback targets retained verified host slot only; does not downgrade engines or databases.
- Repair: verifies current slot and recreates service/recovery setup; if damaged, supply the exact original package and manifest digest to stage a fresh slot. No schema migration or data-root move.
- Uninstall: stops and removes owned supervisor service; requests WSL unit stop if registered, retaining VHD, WSL distro, version slots, config, data, and unrelated native services. No purge mode; an explicit separately designed deletion procedure is required. A failed WSL stop blocks uninstall rather than pretending success.
- SCM: LocalSystem used for initial service query/start and event logging; strict Admin/System-only code and configuration; optional gateway service SID on the pipe only. Narrow runtime operations; no shell or arbitrary command endpoint. LocalSystem is a privileged bootstrap tradeoff pending least-privilege SCM delegation qualification. Don't allow ordinary users to alter service config or binaries.
- Runtime status: `Marb.Host.Windows.exe status` via the named pipe, not a public endpoint. Configure native service names and numeric loopback health URLs only under protected host.json after lane 03/06/09 publish the actual manifests. Empty health configuration intentionally cannot report ready.

## WSL design
Microsoft documents that systemd services alone do not keep a WSL instance alive: https://learn.microsoft.com/windows/wsl/systemd/. WSL distro registration is per Windows user; use a dedicated non-admin local account and Task Scheduler password-logon task, not interactive sign-in or LocalSystem's unrelated distro list. The dedicated-account boot behavior is not yet demonstrated on Windows. A foreground keepalive, explicit systemd unit reconciliation, heartbeat expiry and bounded retries are required. Linux engine DBs must live in the ext4 VHD (not /mnt/c or /mnt/d); dedicated distro registration, VHD and user data are not removed during uninstall. Lane 03 owns actual Linux service manifests and runtime image. Do not enable WSL features implicitly; `Enable-MarbWslPrerequisites.ps1` is an explicit separate action with no auto reboot.

WSL NAT and mirrored networking differ: https://learn.microsoft.com/windows/wsl/networking. Do not proxy or publish engine admin ports externally, modify global .wslconfig or weaken Hyper-V/Windows firewall. Validate numeric loopback host-side readiness with lane 09's actual gateway; guest localhost must not be assumed to be Windows localhost. No automatic DNS/network reconfiguration. See qualification checklist once implemented.

### Register WSL

Lane 03 must supply a verified Linux rootfs tar with WSL systemd enabled, a supported pinned container runtime, and the agreed `marb-stack.service` unit. It must keep persistent DBs inside ext4 and expose only approved ingress/loopback endpoints. No Docker Desktop subscription is required by this design. No rootfs is bundled here.

Create a dedicated local non-administrator account (not a regular desktop login), grant batch logon through normal Windows policy if required, and run:

```powershell
.\Register-MarbWsl.ps1 -Credential (Get-Credential) -RootfsTar C:\MarbBuild\rootfs.tar -RootfsSha256 <trusted-sha> -RootfsSource <verified-https-url> -RootfsVersion <exact-version> -RootfsLicense <license>
```

Task Scheduler stores the password using its password-logon facility, not a Marb file. The account imports/starts its own distro in the selected disk's WSL data subtree. The worker respects PowerShell execution policy; production signing is required. The worker verifies distro identity/path/version, uses a foreground lifetime anchor, starts/probes the fixed systemd unit, publishes heartbeat and retries. Windows host health probes are still required. Stop through `Stop-MarbWsl.ps1`, which requires a nonce-bound unit-inactive acknowledgement before disabling the task. No unregister or VHD deletion. After host upgrade/reinstall, explicitly re-run registration with the same account to bind the worker to the new slot. No rootfs replacement or account migration.

Use `Set-MarbHostConfiguration.ps1 -ConfigurationPath <json>` for validated configuration replacement and rollback if the service fails readiness. `host.example.json` is only a schema example; actual SCM names, health URLs and gateway SID require lane 01/03/06/09 coordination.
