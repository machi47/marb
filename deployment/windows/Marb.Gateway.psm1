#Requires -Version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1')

function Get-MarbGatewayService {
    Get-CimInstance Win32_Service -Filter "Name='MarbGateway'" -OperationTimeoutSec 15
}
function Get-MarbGatewayImagePath($Slot) {
    $exe=Join-Path (Get-MarbSlotPath $Slot Gateway) 'Marb.Api.exe'
    $configuration=(Get-MarbPaths).GatewayRuntime
    if ($exe.Contains('"') -or $configuration.Contains('"')) { throw 'Invalid gateway deployment path.' }
    # Only paths and the approved service-mode flag, never DB/key secrets.
    '"'+$exe+'" --Marb:Host:WindowsServiceEnabled=true "--Marb:Host:WindowsConfigurationPath='+$configuration+'"'
}
function Read-MarbGatewayJournal {
    $paths=Get-MarbPaths
    if (-not (Test-Path -LiteralPath $paths.GatewayJournal -PathType Leaf)) { return $null }
    $journal=Read-MarbJson $paths.GatewayJournal 65536
    if ($journal.schemaVersion -ne 1 -or $journal.phase -notin @('register-pending','prepared','removed') -or
        $journal.gatewaySid -ne (Get-MarbGatewaySid).Value -or $journal.sourceCommit -notmatch '^[a-f0-9]{40}$') {
        throw 'Invalid gateway registration journal.'
    }
    [void](Get-MarbSlotPath $journal.slot Gateway)
    Assert-MarbHash $journal.slot.manifestSha256
    $journal
}
function Assert-MarbGatewayServiceOwned($Service,$Journal) {
    if ($null -eq $Service) { return }
    if ($null -eq $Journal -or $Service.StartName -ne 'NT SERVICE\MarbGateway' -or
        $Service.PathName -cne (Get-MarbGatewayImagePath $Journal.slot)) {
        throw 'Existing gateway service does not match the exact owned registration; no takeover.'
    }
}
function Initialize-MarbGatewayDirectory([string]$Path,[Security.AccessControl.FileSystemRights]$Rights) {
    if (-not (Test-Path -LiteralPath $Path)) { Initialize-MarbDirectory $Path }
    if (-not (Test-Path -LiteralPath (Join-Path $Path '.marb-owned') -PathType Leaf)) { throw 'Unowned gateway directory.' }
    Assert-MarbNoReparse (Join-Path $Path '.marb-owned')
    Set-MarbDelegatedDirectory $Path (Get-MarbGatewaySid) $Rights
}
function Prepare-MarbGatewayRegistration([string]$PackageDirectory,[string]$ManifestSha256) {
    Assert-MarbAdmin
    $paths=Get-MarbPaths
    Assert-MarbPrivateDirectory $paths.State
    Assert-MarbPrivateDirectory $paths.Program
    $host=Read-MarbJson $paths.Journal 65536
    if (-not $host.installed -or $null -ne $host.pending) { throw 'A settled native supervisor installation is required.' }
    [void](Test-MarbSlot $host.active)
    $manifest=Get-MarbManifest $PackageDirectory $ManifestSha256 Gateway
    $journal=Read-MarbGatewayJournal
    $service=Get-MarbGatewayService
    Assert-MarbGatewayServiceOwned $service $journal
    if ($null -ne $journal) {
        if ($journal.slot.manifestSha256 -ne $ManifestSha256 -or $journal.sourceCommit -ne $manifest.sourceCommit) {
            throw 'Gateway package differs from the retained approved registration. Separate compatible upgrade is required.'
        }
        if ($journal.phase -eq 'prepared' -and $null -eq $service) {
            throw 'Previously prepared service is missing; inspect locally before explicit removal/reprepare.'
        }
        if ($null -ne $service -and ($service.State -ne 'Stopped' -or $service.StartMode -ne 'Disabled')) {
            throw 'Gateway preparation requires the exact service stopped and disabled.'
        }
        [void](Test-MarbSlot $journal.slot Gateway)
    } else {
        Initialize-MarbDirectory $paths.GatewaySlots
        $slot=New-MarbSlot $PackageDirectory $ManifestSha256 Gateway
        $journal=[pscustomobject]@{schemaVersion=1;phase='register-pending';slot=$slot
            sourceCommit=$manifest.sourceCommit;gatewaySid=(Get-MarbGatewaySid).Value}
        Write-MarbJson $paths.GatewayJournal $journal
    }
    if ($journal.phase -eq 'removed') {
        if ($null -ne $service) { throw 'Removed gateway registration unexpectedly exists.' }
        $journal.phase='register-pending'
        Write-MarbJson $paths.GatewayJournal $journal
    }
    if ($null -eq $service) {
        # Password is null for an SCM-managed virtual service account; the service
        # is created disabled and is never started by this preparation function.
        $result=Invoke-CimMethod -ClassName Win32_Service -MethodName Create -Arguments @{
            Name='MarbGateway';DisplayName='Marb Gateway';PathName=(Get-MarbGatewayImagePath $journal.slot)
            ServiceType=[byte]16;ErrorControl=[byte]1;StartMode='Disabled';DesktopInteract=$false
            StartName='NT SERVICE\MarbGateway';StartPassword=$null
        } -OperationTimeoutSec 15
        if ($result.ReturnValue -ne 0) { throw "Gateway SCM create failed ($($result.ReturnValue))." }
    }
    $service=Get-MarbGatewayService
    Assert-MarbGatewayServiceOwned $service $journal
    if ($null -eq $service -or $service.State -ne 'Stopped' -or $service.StartMode -ne 'Disabled') {
        throw 'Gateway registration is not confirmed stopped and disabled.'
    }
    $sid=([Security.Principal.NTAccount]::new('NT SERVICE\MarbGateway')).Translate([Security.Principal.SecurityIdentifier])
    if ($sid.Value -ne $journal.gatewaySid) { throw 'SCM virtual-account SID mismatch.' }
    foreach ($root in @($paths.State,$paths.Program,$paths.GatewaySlots)) { Grant-MarbGatewayTraversal $root }
    Set-MarbDelegatedDirectory (Get-MarbSlotPath $journal.slot Gateway) $sid 'ReadAndExecute'
    Initialize-MarbGatewayDirectory $paths.GatewayState 'ReadAndExecute'
    foreach ($name in @('secrets','provider-keys','locator-keys')) {
        $rights=if ($name -eq 'secrets') { 'ReadAndExecute' } else { 'Modify' }
        Initialize-MarbGatewayDirectory (Join-Path $paths.GatewayState $name) $rights
    }
    $journal.phase='prepared'
    Write-MarbJson $paths.GatewayJournal $journal
    [pscustomobject]@{phase='prepared-disabled';version=$journal.slot.version;sourceCommit=$journal.sourceCommit
        gatewaySid=$sid.Value;runtimeConfigured=(Test-Path -LiteralPath $paths.GatewayRuntime -PathType Leaf)
        activation='requires-reviewed-canonical-core-service-contract-and-provider-topology'}
}
function Stop-MarbGatewayRegistration($Journal,[switch]$Remove) {
    Assert-MarbAdmin
    $paths=Get-MarbPaths
    if ($null -eq $Journal) { throw 'No owned gateway registration.' }
    $service=Get-MarbGatewayService
    Assert-MarbGatewayServiceOwned $service $Journal
    if ($null -ne $service) {
        # Disable first so the supervisor/SCM cannot race an intentional stop.
        $result=Invoke-CimMethod -InputObject $service -MethodName Change -Arguments @{StartMode='Disabled'} -OperationTimeoutSec 15
        if ($result.ReturnValue -ne 0) { throw "Gateway disable failed ($($result.ReturnValue))." }
        $controller=Get-Service -Name MarbGateway
        try {
            if ($controller.Status -ne 'Stopped') {
                if ($controller.Status -ne 'StopPending') { $controller.Stop() }
                $controller.WaitForStatus([ServiceProcess.ServiceControllerStatus]::Stopped,[TimeSpan]::FromSeconds(30))
            }
        } finally { $controller.Dispose() }
        $service=Get-MarbGatewayService
        Assert-MarbGatewayServiceOwned $service $Journal
        if ($null -eq $service -or $service.State -ne 'Stopped' -or $service.StartMode -ne 'Disabled') {
            throw 'Gateway stop not confirmed.'
        }
        if ($Remove) {
            $result=Invoke-CimMethod -InputObject $service -MethodName Delete -OperationTimeoutSec 15
            if ($result.ReturnValue -ne 0) { throw "Gateway registration deletion failed ($($result.ReturnValue))." }
            $timer=[Diagnostics.Stopwatch]::StartNew()
            while ($null -ne (Get-MarbGatewayService) -and $timer.Elapsed.TotalSeconds -lt 30) {
                Start-Sleep -Milliseconds 250
            }
            if ($null -ne (Get-MarbGatewayService)) { throw 'Gateway deletion has not settled.' }
        }
    } elseif (-not $Remove -and $Journal.phase -ne 'removed') {
        throw 'Owned gateway registration missing; stop cannot be certified.'
    }
    if ($Remove) {
        $Journal.phase='removed'
        Write-MarbJson $paths.GatewayJournal $Journal
    }
    [pscustomobject]@{phase=$(if ($Remove) {'removed-registration'} else {'stopped-disabled'});dataRetained=$true}
}
function Copy-MarbGatewaySecret([string]$Source,[string]$Target,[long]$MaximumBytes) {
    Assert-MarbNoReparse $Source
    Assert-MarbNoReparse $Target
    $file=Get-Item -LiteralPath $Source
    if ($file.PSIsContainer -or $file.Length -le 0 -or $file.Length -gt $MaximumBytes) { throw 'Invalid gateway secret file size.' }
    $hash=Get-MarbSha $file.FullName
    if (Test-Path -LiteralPath $Target -PathType Leaf) {
        if ((Get-Item -LiteralPath $Target).Length -ne $file.Length -or (Get-MarbSha $Target) -ne $hash) {
            throw 'Existing gateway secret differs; no implicit replacement or key rotation.'
        }
    } else { Copy-MarbCheckedFile $file.FullName $Target $hash $file.Length }
    # Intentionally do not output connection/password hashes.
}
Export-ModuleMember -Function *-MarbGateway*
