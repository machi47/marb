#Requires -Version 5.1
[CmdletBinding(SupportsShouldProcess)]
param(
    [ValidateSet('Install','Inspect')][string]$Action='Inspect',
    [string]$SlotName,
    [switch]$AcceptVendorInstallerEffects,
    [switch]$EnableUnattendedMode
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'Marb.Native.psm1') -Force
Assert-MarbAdmin
$paths=Get-MarbPaths
$journalPath=Join-Path $paths.State 'tailscale-activation.json'
$pins=Read-MarbJson (Join-Path $PSScriptRoot 'native-pins.json') 65536
$pin=@($pins.artifacts | Where-Object id -eq 'tailscale')
if ($pins.schemaVersion -ne 1 -or $pins.architecture -ne 'win-x64' -or $pin.Count -ne 1 -or $pin[0].format -ne 'msi') {
    throw 'Invalid Tailscale pin.'
}
$version=$pin[0].version
function Get-TailscaleService {
    Get-CimInstance Win32_Service -Filter "Name='Tailscale'" -OperationTimeoutSec 15
}
function Read-InstalledProduct($Journal) {
    $code=[Guid]::Empty
    if (-not [Guid]::TryParseExact([string]$Journal.productCode,'B',[ref]$code)) { throw 'Invalid journal product code.' }
    $key='HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\'+$code.ToString('B').ToUpperInvariant()
    if (-not (Test-Path -LiteralPath $key)) { return $null }
    Get-ItemProperty -LiteralPath $key -ErrorAction Stop
}
function Get-ActivationState($Journal) {
    $service=Get-TailscaleService
    $product=Read-InstalledProduct $Journal
    if ($null -eq $product -or $null -eq $service) {
        return [pscustomobject]@{state='activation-unconfirmed';productPresent=($null -ne $product);servicePresent=($null -ne $service);version=$Journal.version}
    }
    if ($product.DisplayName -ne 'Tailscale' -or $product.DisplayVersion -ne $Journal.version) {
        throw 'Installed Tailscale product no longer matches journal; do not automatically downgrade.'
    }
    [pscustomobject]@{state='vendor-package-installed-unqualified';version=$Journal.version
        serviceRunning=([string]$service.State -eq 'Running');unattendedRequested=[bool]$Journal.unattended
        login='not-verified';physicalColdBoot='not-verified';rebootRequired=($Journal.exitCode -eq 3010)}
}
$mutex=[Threading.Mutex]::new($false,'Global\MarbInstall.v1')
$locked=$false
try {
    try { $locked=$mutex.WaitOne([TimeSpan]::FromSeconds(10)) } catch [Threading.AbandonedMutexException] { $locked=$true }
    if (-not $locked) { throw 'Another lifecycle operation is active.' }
    Assert-MarbPrivateDirectory $paths.State
    Assert-MarbPrivateDirectory $paths.Program
    $journal=$null
    if (Test-Path -LiteralPath $journalPath -PathType Leaf) {
        $journal=Read-MarbJson $journalPath 65536
        if ($journal.schemaVersion -ne 1 -or $journal.version -ne $version) { throw 'Unsupported Tailscale activation journal.' }
    }
    if ($Action -eq 'Inspect') {
        if ($null -eq $journal) {
            [pscustomobject]@{state=$(if ($null -eq (Get-TailscaleService)) {'not-installed-by-marb'} else {'existing-unmanaged-service'})
                version=$version;login='not-verified'} | ConvertTo-Json
        } else { Get-ActivationState $journal | ConvertTo-Json }
        return
    }
    if (-not $AcceptVendorInstallerEffects -or -not $SlotName) {
        throw 'Explicit -AcceptVendorInstallerEffects and a verified staged MSI slot are required. Vendor install can configure its own service, driver and firewall.'
    }
    $package=Get-MarbStagedPackage $SlotName 'tailscale' $version 'msi'
    if ($pin[0].sha256 -and $package.receipt.packageSha256 -ne $pin[0].sha256) { throw 'Package differs from pinned digest.' }
    $identity=Get-MarbMsiIdentity $package.path
    $productCode=Assert-MarbTailscaleMsiIdentity $identity $version
    if ($null -ne $journal) {
        if ($journal.packageSha256 -ne $package.receipt.packageSha256 -or $journal.productCode -ne $productCode -or
            [bool]$journal.unattended -ne $EnableUnattendedMode.IsPresent) { throw 'Existing activation does not match requested package/policy.' }
        $observed=Get-ActivationState $journal
        if ($observed.state -eq 'vendor-package-installed-unqualified') { $observed | ConvertTo-Json; return }
        throw 'An interrupted or failed Windows Installer transaction is unresolved. Inspect Windows Installer locally; do not blindly rerun or remove the package.'
    }
    # Do not take over an existing VPN installation, its auth state or upgrade policy.
    if ($null -ne (Get-TailscaleService) -or (Test-Path -LiteralPath (Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Tailscale'))) {
        throw 'Existing Tailscale installation detected; retain and manage it through the official client.'
    }
    $probe=[pscustomobject]@{productCode=$productCode}
    if ($null -ne (Read-InstalledProduct $probe)) { throw 'Existing MSI product detected.' }
    if (-not $PSCmdlet.ShouldProcess('Verified official Tailscale MSI','Install without automatic reboot or login')) { return }
    $journal=[pscustomobject]@{schemaVersion=1;version=$version;productCode=$productCode
        slot=$SlotName;packageSha256=$package.receipt.packageSha256;unattended=$EnableUnattendedMode.IsPresent
        state='install-pending';exitCode=$null}
    Write-MarbJson $journalPath $journal
    $args='/i "'+$package.path+'" /qn /norestart TS_NOLAUNCH=1'
    if ($EnableUnattendedMode) { $args+=' TS_UNATTENDEDMODE=always' }
    $start=[Diagnostics.ProcessStartInfo]::new((Join-Path $env:SystemRoot 'System32\msiexec.exe'),$args)
    $start.UseShellExecute=$false
    $start.CreateNoWindow=$true
    $p=[Diagnostics.Process]::Start($start)
    try {
        if (-not $p.WaitForExit(600000)) {
            # Killing a client is not a transactional MSI rollback. Leave the
            # durable pending record, never retry automatically or reboot.
            throw 'MSI transaction did not finish within ten minutes; inspect Windows Installer. No second transaction started.'
        }
        $journal.exitCode=$p.ExitCode
        $journal.state=if ($p.ExitCode -eq 0) {'vendor-exit-success'} elseif ($p.ExitCode -eq 3010) {'reboot-required'} else {'vendor-exit-failure'}
        Write-MarbJson $journalPath $journal
        if ($p.ExitCode -notin @(0,3010)) { throw "Vendor installer failed or returned unexpected exit code $($p.ExitCode)." }
        $observed=Get-ActivationState $journal
        $observed | ConvertTo-Json
        if ($observed.state -ne 'vendor-package-installed-unqualified' -and $p.ExitCode -ne 3010) {
            throw 'Installer exit success did not establish expected product/service registration.'
        }
    } finally { $p.Dispose() }
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
