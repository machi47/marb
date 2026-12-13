#Requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ConfigPath)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$wsl = Join-Path $env:SystemRoot 'System32\wsl.exe'
$keepalive = $null
function Read-WorkerJson([string]$Path,[long]$Maximum=65536) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.Length -gt $Maximum -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unsafe worker configuration.' }
    Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json
}
function Write-WorkerJson([string]$Path,$Value) {
    $temp = "$Path.$([Guid]::NewGuid().ToString('N')).tmp"
    try {
        [IO.File]::WriteAllText($temp,($Value | ConvertTo-Json -Compress),[Text.UTF8Encoding]::new($false))
        if ([IO.File]::Exists($Path)) { [IO.File]::Replace($temp,$Path,[NullString]::Value) }
        else { [IO.File]::Move($temp,$Path) }
    } finally { if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) } }
}
function Start-WslProcess([string]$Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new($wsl,$Arguments)
    $start.UseShellExecute=$false; $start.CreateNoWindow=$true
    [Diagnostics.Process]::Start($start)
}
function Invoke-Wsl([string]$Arguments,[int]$TimeoutSeconds) {
    $p = Start-WslProcess $Arguments
    try {
        if (-not $p.WaitForExit($TimeoutSeconds*1000)) {
            try { $p.Kill() } catch {}
            throw 'WSL command deadline exceeded.'
        }
        $p.ExitCode
    } finally { $p.Dispose() }
}
function Get-RegisteredDistro {
    # Read only; registry metadata is a defensive ownership check, not a supported write API.
    $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Lxss'
    if (-not (Test-Path -LiteralPath $key)) { return $null }
    $entries = @(Get-ChildItem -LiteralPath $key | ForEach-Object {
        $properties = Get-ItemProperty -LiteralPath $_.PSPath
        if ($properties.PSObject.Properties['DistributionName'] -and $properties.DistributionName -eq 'MarbRuntime') { $properties }
    })
    if ($entries.Count -gt 1) { throw 'Ambiguous WSL registration.' }
    if ($entries.Count -eq 0) { return $null }
    $entry = $entries[0]
    if (-not $entry.PSObject.Properties['BasePath'] -or -not $entry.PSObject.Properties['Version']) {
        throw 'WSL registration metadata incomplete.'
    }
    $actual = ([string]$entry.BasePath) -replace '^\\\\\?\\',''
    if ([IO.Path]::GetFullPath($actual).TrimEnd('\') -ne [IO.Path]::GetFullPath($config.installPath).TrimEnd('\') -or
        [int]$entry.Version -ne 2) { throw 'Existing distro is not the dedicated Marb WSL2 distribution.' }
    $entry
}
# Preserve heartbeat v1 exactly for retained older host slots. The separate
# phase file is diagnostic, never sufficient to mark the engine healthy.
function Set-Heartbeat([bool]$Healthy,
    [ValidateSet('importing','preparing','starting','health-check','healthy','degraded','stopping','stopped')][string]$Phase='degraded') {
    $script:lastHealthy=$Healthy
    $observed=[DateTimeOffset]::UtcNow.ToString('o')
    Write-WorkerJson (Join-Path $config.statusPath 'phase.json') @{observedAt=$observed;phase=$Phase}
    Write-WorkerJson (Join-Path $config.statusPath 'heartbeat.json') @{observedAt=$observed;healthy=$Healthy}
}
function Get-WslUnitState([ValidateSet('marb-stack.service','marb-wsl-prepare.service')][string]$Unit) {
    $args=$prefix+'/usr/bin/systemctl show --no-pager --property=LoadState --property=ActiveState '+$Unit
    $start=[Diagnostics.ProcessStartInfo]::new($wsl,$args)
    $start.UseShellExecute=$false; $start.CreateNoWindow=$true
    $start.RedirectStandardOutput=$true; $start.RedirectStandardError=$true
    $start.StandardOutputEncoding=[Text.UTF8Encoding]::new($false)
    $p=[Diagnostics.Process]::Start($start)
    try {
        # Fixed systemd query; cap accepted output and never log guest stderr.
        $out=$p.StandardOutput.ReadToEndAsync()
        $err=$p.StandardError.ReadToEndAsync()
        if (-not $p.WaitForExit(15000)) { try { $p.Kill() } catch {}; throw 'WSL unit-state deadline exceeded.' }
        if (-not $out.Wait(1000) -or -not $err.Wait(1000) -or $p.ExitCode -ne 0 -or $out.Result.Length -gt 4096) {
            throw 'Guest unit state unavailable.'
        }
        $lines=@($out.Result -split '\r?\n' | Where-Object { $_ })
        $load=@($lines | Where-Object { $_ -ceq 'LoadState=loaded' })
        $state=@($lines | Where-Object { $_ -cmatch '^ActiveState=(active|inactive|activating|deactivating|failed|reloading|maintenance|refreshing)$' })
        if ($load.Count -ne 1 -or $state.Count -ne 1 -or $lines.Count -ne 2) { throw 'Unrecognized guest unit state.' }
        $state[0].Substring('ActiveState='.Length)
    } finally { $p.Dispose() }
}
function Get-StopRequest {
    $path = Join-Path ([IO.Path]::GetDirectoryName($ConfigPath)) 'stop.json'
    if (Test-Path -LiteralPath $path -PathType Leaf) {
        $stop = Read-WorkerJson $path 4096
        if ($stop.nonce -notmatch '^[a-f0-9]{32}$') { throw 'Invalid stop request.' }
        $stop
    }
}
function Stop-Keepalive {
    if ($null -ne $script:keepalive) {
        try { if (-not $script:keepalive.HasExited) { $script:keepalive.Kill() } }
        finally { $script:keepalive.Dispose(); $script:keepalive=$null }
    }
}
function Get-MarbSha([string]$Path) {
    $stream=[IO.FileStream]::new($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    $hash=[Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-','').ToLowerInvariant() }
    finally { $hash.Dispose(); $stream.Dispose() }
}
function Ensure-Distro {
    if ($null -ne (Get-RegisteredDistro)) { return }
    if (Test-Path -LiteralPath $config.installPath) {
        if (@(Get-ChildItem -LiteralPath $config.installPath -Force).Count -ne 0) {
            throw 'Unregistered WSL data exists. Refusing import or deletion; manual recovery required.'
        }
    } else { [void][IO.Directory]::CreateDirectory($config.installPath) }
    Set-Heartbeat $false 'importing'
    if ($seeded) {
        $manifest=Read-WorkerJson $config.seedManifestPath 262144
        if ((Get-MarbSha $config.seedManifestPath) -ne $config.seedManifestSha256 -or
            $manifest.format -ne 1 -or $manifest.platform -ne 'wsl2-amd64' -or
            $manifest.rootfsSha256 -ne $config.rootfsSha256 -or $manifest.rootfsBytes -ne $config.rootfsBytes -or
            (Get-Item -LiteralPath $config.rootfsPath).Length -ne $config.rootfsBytes) { throw 'Approved seed manifest or archive length changed.' }
    }
    $actual = Get-MarbSha $config.rootfsPath
    if ($actual -ne $config.rootfsSha256) { throw 'WSL rootfs digest mismatch.' }
    $arguments = '--import MarbRuntime "' + $config.installPath + '" "' + $config.rootfsPath + '" --version 2'
    if ((Invoke-Wsl $arguments 900) -ne 0 -or $null -eq (Get-RegisteredDistro)) {
        throw 'Dedicated WSL import failed. No data was deleted.'
    }
}
$config = Read-WorkerJson $ConfigPath
if ($config.schemaVersion -ne 1 -or $config.rootfsSha256 -notmatch '^[a-fA-F0-9]{64}$' -or
    [Security.Principal.WindowsIdentity]::GetCurrent().User.Value -ne $config.accountSid -or
    -not [IO.File]::Exists($wsl)) { throw 'Invalid runtime identity or missing WSL.' }
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'WSL account must not be elevated.' }
foreach ($path in @($config.installPath,$config.rootfsPath,$config.statusPath)) {
    if ($path -notmatch '^[A-Za-z]:\\' -or $path.Contains('"') -or $path.EndsWith('\')) { throw 'Invalid runtime path.' }
}
$seeded=$null -ne $config.PSObject.Properties['seedManifestSha256']
if ($seeded -and ($config.seedManifestSha256 -notmatch '^[a-fA-F0-9]{64}$' -or
    $config.seedManifestPath -ne (Join-Path ([IO.Path]::GetDirectoryName($config.rootfsPath)) 'manifest.json') -or
    $config.rootfsBytes -le 0 -or $config.rootfsBytes -gt 8GB)) { throw 'Invalid immutable seed binding.' }
$prefix = '--distribution MarbRuntime --user root --exec '
$delay=5
$script:lastHealthy=$false
$stopConfirmed=$false
# A task re-registration, retry or manual invocation must never run two
# reconcilers for the same distribution. This is a non-admin account lock.
$lockPath=Join-Path $config.statusPath 'worker.lock'
$workerLock=[IO.FileStream]::new($lockPath,[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
try {
    while ($true) {
        try {
            $stop = Get-StopRequest
            if ($null -ne $stop) {
                Set-Heartbeat $false 'stopping'
                if ($null -ne (Get-RegisteredDistro)) {
                    # First-boot preparation may be pulling images for up to
                    # five hours. Cancel that fixed unit together with the stack;
                    # never wait for the five-hour startup job or terminate WSL.
                    $units=if ($seeded) {'marb-stack.service marb-wsl-prepare.service'} else {'marb-stack.service'}
                    if ((Invoke-Wsl ($prefix + '/usr/bin/systemctl stop '+$units) 400) -ne 0) {
                        throw 'Guest service stop was not confirmed.'
                    }
                    foreach ($unit in $units.Split(' ')) {
                        if ((Get-WslUnitState $unit) -ne 'inactive') { throw 'Guest service is not confirmed inactive.' }
                    }
                } elseif ((Test-Path -LiteralPath $config.installPath) -and
                    @(Get-ChildItem -LiteralPath $config.installPath -Force).Count -ne 0) {
                    throw 'Unregistered WSL data exists; import quiescence cannot be certified.'
                }
                Stop-Keepalive
                $stopConfirmed=$true
                Set-Heartbeat $false 'stopped'
                Write-WorkerJson (Join-Path $config.statusPath 'stopped.json') @{ nonce=$stop.nonce; stopped=$true }
                exit 0
            }
            Ensure-Distro
            # A stop arriving during import must be observed before starting engines.
            if ($null -ne (Get-StopRequest)) { continue }
            # systemd units alone are not a WSL lifetime anchor.
            if ($null -eq $keepalive -or $keepalive.HasExited) {
                Stop-Keepalive
                $keepalive = Start-WslProcess ($prefix + '/usr/bin/sleep infinity')
            }
            $stack=Get-WslUnitState 'marb-stack.service'
            $prepare=if ($seeded) { Get-WslUnitState 'marb-wsl-prepare.service' } else { 'active' }
            if ($prepare -eq 'activating') {
                # Lane 03 owns the durable first-fetch journal and 5h deadline.
                # Poll asynchronously, do not re-import/restart a running prepare.
                Set-Heartbeat $false 'preparing'
                Start-Sleep -Seconds 10
                continue
            }
            if ($stack -in @('activating','reloading','refreshing') -or $prepare -in @('deactivating','reloading','refreshing')) {
                Set-Heartbeat $false 'starting'
                Start-Sleep -Seconds 10
                continue
            }
            if ($stack -eq 'deactivating') {
                Set-Heartbeat $false 'starting'
                Start-Sleep -Seconds 10
                continue
            }
            if ($stack -ne 'active' -or $prepare -ne 'active') {
                if ((Invoke-Wsl ($prefix + '/usr/bin/systemctl start --no-block marb-stack.service') 30) -ne 0) {
                    throw 'Guest service start request failed.'
                }
                Set-Heartbeat $false $(if ($prepare -ne 'active') {'preparing'} else {'starting'})
                Start-Sleep -Seconds $delay
                $delay=[Math]::Min(60,$delay*2)
                continue
            }
            # Active oneshot units are not proof that the containers are healthy.
            if (-not $script:lastHealthy) { Set-Heartbeat $false 'health-check' }
            if ($keepalive.HasExited -or (Invoke-Wsl ($prefix + '/usr/bin/python3 /opt/marb-host/host.py health') 100) -ne 0) {
                throw 'Guest engine health is not confirmed.'
            }
            Set-Heartbeat $true 'healthy'
            $delay=5
            Start-Sleep -Seconds 10
        } catch {
            try { Set-Heartbeat $false } catch {}
            Write-Warning ("WSL reconciliation failed: " + $_.Exception.GetType().Name)
            # Keep the lifetime anchor during transient engine/health failures.
            Start-Sleep -Seconds $delay
            $delay=[Math]::Min(60,$delay*2)
        }
    }
} finally {
    Stop-Keepalive
    # Preserve a just-published stop acknowledgement/phase.
    try {
        if ($stopConfirmed) { Set-Heartbeat $false 'stopped' }
        else { Set-Heartbeat $false 'degraded' }
    } catch {}
    $workerLock.Dispose()
}
