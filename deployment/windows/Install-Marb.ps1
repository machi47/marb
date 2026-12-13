#Requires -Version 5.1
[CmdletBinding()]
param(
    [ValidateSet('Preflight','Install','Upgrade','Repair','Rollback','Uninstall','Status')]
    [string]$Action = 'Preflight',
    [string]$DataRoot,
    [string]$PackageDirectory,
    [string]$ManifestSha256,
    [switch]$RequireReady
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1') -Force
Assert-MarbAdmin
$paths = Get-MarbPaths
if ($Action -eq 'Preflight') { Get-MarbPreflight | ConvertTo-Json -Depth 8; return }

$mutex = [Threading.Mutex]::new($false,'Global\MarbInstall.v1')
$locked = $false
try {
    try { $locked = $mutex.WaitOne([TimeSpan]::FromSeconds(10)) }
    catch [Threading.AbandonedMutexException] { $locked=$true }
    if (-not $locked) { throw 'Another Marb lifecycle operation is active.' }
    if ($Action -eq 'Status') {
        Assert-MarbPrivateDirectory $paths.State
        $state = Read-MarbJson $paths.Journal
        $status = $null
        if ($state.installed) {
            $status = Get-MarbStatus (Test-MarbSlot $state.active)
        }
        [pscustomobject]@{ installation=$state; host=$status } | ConvertTo-Json -Depth 12
        return
    }

    if ($Action -in @('Install','Upgrade')) {
        $preflight = Get-MarbPreflight
        if (-not $preflight.supportedWindows -or -not $preflight.x64) { throw 'Windows 11 x64 required.' }
        if (-not $PackageDirectory -or -not $ManifestSha256) { throw 'A host bundle and independently trusted manifest SHA-256 are required.' }
        [void](Get-MarbManifest $PackageDirectory $ManifestSha256)
    }
    if ($Action -eq 'Install') {
        [void](Assert-MarbDataRoot $DataRoot)
        Initialize-MarbDirectory $paths.State
        Initialize-MarbDirectory $paths.Program
        Initialize-MarbDirectory $paths.Slots
    } else {
        Assert-MarbPrivateDirectory $paths.State
        Assert-MarbPrivateDirectory $paths.Program
        Assert-MarbPrivateDirectory $paths.Slots
    }
    if (Test-Path -LiteralPath $paths.Journal -PathType Leaf) {
        $state = Read-MarbJson $paths.Journal
        if ($state.schemaVersion -ne 1) { throw 'Unsupported install journal.' }
    } else {
        if ($Action -ne 'Install' -or $null -ne (Get-MarbService)) { throw 'No owned installation journal.' }
        Initialize-MarbDirectory $DataRoot '.marb-data'
        $state = [pscustomobject]@{ schemaVersion=1; dataRoot=$DataRoot; installed=$false; active=$null; previous=$null; pending=$null }
        if (Test-Path -LiteralPath $paths.Config) { throw 'Unexpected host configuration without install journal.' }
        Write-MarbJson $paths.Journal $state
    }
    if (-not (Test-Path -LiteralPath $paths.Config -PathType Leaf)) {
        if ($Action -ne 'Install' -or $state.installed -or $null -ne $state.pending) { throw 'Host configuration missing; restore from a trusted backup.' }
        Write-MarbJson $paths.Config @{
            schemaVersion=1; dataRoot=$state.dataRoot; minimumFreeBytes=10GB; gameProcessNames=@()
            balancedConcurrency=2; nativeServices=@(); healthProbes=@(); wslEnabled=$false; gatewaySid=$null
        }
    }
    $binding=Read-MarbWslBinding $paths
    if ($null -ne $binding.pending) {
        throw 'Interrupted WSL binding. Re-run Register-MarbWsl.ps1 with the same account before changing host slots or uninstalling. Stop-MarbWsl remains available.'
    }
    if ($null -ne $state.pending) {
        if ($Action -notin @('Repair','Rollback')) { throw 'Interrupted activation. Run Repair to restore the prior known slot first.' }
        Restore-MarbPending $state
        if ($Action -eq 'Rollback') { return }
    }
    if ($DataRoot -and $DataRoot -ne $state.dataRoot) { throw 'Changing data roots requires an explicit migration, not install/upgrade.' }
    if ($Action -eq 'Uninstall') {
        Request-MarbWslStop
        Remove-MarbService @($state.active,$state.previous)
        $state.installed=$false
        Write-MarbJson $paths.Journal $state
        Write-Output 'Supervisor removed; data, config, WSL registration/VHD, versions, and unrelated native services retained.'
        return
    }
    [void](Assert-MarbDataRoot $state.dataRoot -SkipMinimum:($Action -in @('Repair','Rollback')))
    Assert-MarbPrivateDirectory $state.dataRoot
    if (-not (Test-Path -LiteralPath (Join-Path $state.dataRoot '.marb-data') -PathType Leaf)) { throw 'Data marker missing.' }
    $config = Read-MarbJson $paths.Config
    if ($config.schemaVersion -ne 1 -or $config.dataRoot -ne $state.dataRoot) { throw 'Host config/journal mismatch.' }
    if ($Action -eq 'Install' -and $state.installed) { throw 'Already installed; use Upgrade or Repair.' }
    if ($Action -in @('Upgrade','Repair','Rollback') -and -not $state.installed) { throw 'No installed supervisor; use Install.' }
    Assert-MarbServiceOwned (Get-MarbService) @($state.active,$state.previous)
    $priorReady = $false
    if ($state.installed) {
        try { $priorReady = [bool](Get-MarbStatus (Test-MarbSlot $state.active)).ready }
        catch { if ($Action -eq 'Upgrade') { throw 'Cannot confirm current host state. Repair before upgrading.' } }
    }
    switch ($Action) {
        { $_ -in @('Install','Upgrade') } {
            $candidate = New-MarbSlot $PackageDirectory $ManifestSha256
            break
        }
        'Repair' {
            $candidate = $state.active
            if ($PackageDirectory) {
                # Re-stage a clean copy of the exact same manifest, without replacing existing files.
                if ($ManifestSha256 -ne $state.active.manifestSha256) { throw 'Repair requires the same manifest; use Upgrade for a different payload.' }
                $candidate = New-MarbSlot $PackageDirectory $ManifestSha256
            }
            break
        }
        'Rollback' {
            if ($null -eq $state.previous) { throw 'No prior known-good host slot.' }
            $candidate = $state.previous
            break
        }
        default { throw 'Unsupported lifecycle operation.' }
    }
    $state.pending = [pscustomobject]@{ candidate=$candidate; oldActive=$state.active; oldPrevious=$state.previous
        oldInstalled=$state.installed; requireReady=$priorReady }
    Write-MarbJson $paths.Journal $state
    try {
        Set-MarbService $candidate @($state.active,$state.previous,$candidate)
        $status = Wait-MarbHost $candidate ($RequireReady.IsPresent -or $priorReady)
        if ($null -eq $state.active -or $state.active.slot -ne $candidate.slot) {
            if ($Action -ne 'Repair') { $state.previous=$state.active }
        }
        $state.active=$candidate; $state.installed=$true; $state.pending=$null
        Write-MarbJson $paths.Journal $state
        $status | ConvertTo-Json -Depth 10
    } catch {
        $failure = $_
        # Keep the durable pending record if automatic rollback fails.
        $persisted = Read-MarbJson $paths.Journal
        try { Restore-MarbPending $persisted }
        catch { Write-Warning 'Automatic rollback failed; journal and all data retained. Repair must resolve it.' }
        throw $failure
    }
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
