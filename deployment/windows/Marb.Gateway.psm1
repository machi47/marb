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
    if ($journal.schemaVersion -ne 1 -or $journal.phase -notin @('register-pending','prepared','start-pending','active','removed') -or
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
    $hostState=Read-MarbJson $paths.Journal 65536
    if (-not $hostState.installed -or $null -ne $hostState.pending) { throw 'A settled native supervisor installation is required.' }
    [void](Test-MarbSlot $hostState.active)
    $manifest=Get-MarbManifest $PackageDirectory $ManifestSha256 Gateway
    $journal=Read-MarbGatewayJournal
    $service=Get-MarbGatewayService
    Assert-MarbGatewayServiceOwned $service $journal
    if ($null -ne $journal) {
        if ($journal.phase -in @('start-pending','active')) { throw 'Stop the existing activation before preparing again.' }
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
    if ($Remove) { $Journal.phase='removed' }
    elseif ($Journal.phase -ne 'removed') { $Journal.phase='prepared' }
    Write-MarbJson $paths.GatewayJournal $Journal
    [pscustomobject]@{phase=$(if ($Remove) {'removed-registration'} else {'stopped-disabled'});dataRetained=$true}
}

# Read only local Windows listener metadata; no port scanning, firewall
# mutation, forwarding, or test requests to unrelated network endpoints.
function Get-MarbGatewayListenerSnapshot([uint32]$ProcessId,[uint16]$Port) {
    if ($ProcessId -eq 0 -or $Port -eq 0) { throw 'Invalid listener observation identity.' }
    Get-CimInstance -Namespace 'root/StandardCimv2' -ClassName MSFT_NetTCPConnection -Filter "State=2 AND (OwningProcess=$ProcessId OR LocalPort=$Port)" -OperationTimeoutSec 15 -ErrorAction Stop
}
function Assert-MarbGatewayListenerSet([uint32]$ProcessId,[uint16]$Port,[string[]]$Addresses,[object[]]$Listeners) {
    if ($ProcessId -eq 0 -or $Port -eq 0 -or $Addresses.Count -lt 1 -or $Addresses.Count -gt 16) {
        throw 'Invalid expected listener set.'
    }
    $expected=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($address in $Addresses) {
        $ip=$null
        if (-not [Net.IPAddress]::TryParse($address,[ref]$ip) -or
            $ip.Equals([Net.IPAddress]::Any) -or $ip.Equals([Net.IPAddress]::IPv6Any) -or
            $ip.IsIPv4MappedToIPv6 -or $address.Contains('%') -or -not $expected.Add($ip.ToString())) {
            throw 'Invalid explicit listener address.'
        }
    }
    $observed=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($listener in $Listeners) {
        if ([uint32]$listener.OwningProcess -ne $ProcessId -or [uint16]$listener.LocalPort -ne $Port) {
            throw 'Gateway PID has an extra listener or its approved port is shared by another process.'
        }
        $ip=$null
        if (-not [Net.IPAddress]::TryParse([string]$listener.LocalAddress,[ref]$ip) -or
            -not $expected.Contains($ip.ToString()) -or -not $observed.Add($ip.ToString())) {
            throw 'Unexpected or duplicate gateway listener address.'
        }
    }
    if (-not $observed.SetEquals($expected)) { throw 'Gateway listener set is incomplete.' }
}
function Assert-MarbGatewayListeners($Journal,$Ingress) {
    $service=Get-MarbGatewayService
    Assert-MarbGatewayServiceOwned $service $Journal
    if ($null -eq $service -or $service.State -ne 'Running' -or $service.ProcessId -eq 0) {
        throw 'Gateway listener ownership cannot be confirmed.'
    }
    $owner=[uint32]$service.ProcessId
    $origin=[Uri]$Ingress.origin
    $snapshot=@(Get-MarbGatewayListenerSnapshot $owner ([uint16]$origin.Port))
    Assert-MarbGatewayListenerSet $owner ([uint16]$origin.Port) @($Ingress.bindAddresses) $snapshot
    $service=Get-MarbGatewayService
    Assert-MarbGatewayServiceOwned $service $Journal
    if ($null -eq $service -or $service.State -ne 'Running' -or $service.ProcessId -ne $owner) {
        throw 'Gateway process changed during listener observation.'
    }
}

function Get-MarbGatewayHealth([string]$HostExe) {
    $result=(& $HostExe probe-gateway-runtime | Out-String)
    if ($LASTEXITCODE -ne 0 -or $result.Length -gt 4096) { throw 'Gateway runtime probe failed.' }
    $health=$result | ConvertFrom-Json
    if ($health.live -isnot [bool] -or $health.ready -isnot [bool] -or
        $health.anonymousDenied -isnot [bool] -or $health.activationReady -isnot [bool] -or
        $health.activationReady -ne ($health.live -and $health.ready -and $health.anonymousDenied)) {
        throw 'Invalid local gateway probe response.'
    }
    $health
}
function Get-MarbGatewaySupervisorConfig($Config,$Journal,$Ingress,[bool]$Monitor) {
    # Dedicated fixed service only; preserve all peer components. Never permit
    # another configured service to use the gateway ID or pin.
    $copy=($Config | ConvertTo-Json -Depth 20 -Compress | ConvertFrom-Json)
    if ($copy.gatewaySid -and $copy.gatewaySid -ne $Journal.gatewaySid) { throw 'Existing host gateway SID differs.' }
    $copy.gatewaySid=$Journal.gatewaySid
    $existing=@($copy.nativeServices | Where-Object { $_.id -eq 'gateway' -or $_.name -eq 'MarbGateway' })
    if ($existing.Count -gt 1 -or ($existing.Count -eq 1 -and
        ($existing[0].id -ne 'gateway' -or $existing[0].name -ne 'MarbGateway'))) { throw 'Gateway service ID collision.' }
    $origin=[Uri]$Ingress.origin
    $loopback=if ('127.0.0.1' -in @($Ingress.bindAddresses)) {'127.0.0.1'} elseif ('::1' -in @($Ingress.bindAddresses)) {'[::1]'} else { throw 'Explicit loopback gateway binding required.' }
    $url='https://'+$loopback+':'+$origin.Port+'/health/ready'
    $probes=@($copy.healthProbes | Where-Object id -eq 'gateway-ready')
    if ($probes.Count -gt 1 -or ($probes.Count -eq 1 -and
        ($probes[0].uri -ne $url -or $probes[0].certificateSha256 -ne $Ingress.fingerprint))) { throw 'Existing gateway readiness pin differs.' }
    if ($Monitor -or $existing.Count -eq 1) {
        $copy.nativeServices=@($copy.nativeServices | Where-Object { $_.id -ne 'gateway' -and $_.name -ne 'MarbGateway' })
        $copy.nativeServices+=@([pscustomobject]@{id='gateway';name='MarbGateway';required=$true;autoStart=$false;healthUri=$null})
    }
    if ($Monitor -or $probes.Count -eq 1) {
        $copy.healthProbes=@($copy.healthProbes | Where-Object id -ne 'gateway-ready')
        $copy.healthProbes+=@([pscustomobject]@{id='gateway-ready';uri=$url;required=$true;certificateSha256=$Ingress.fingerprint})
    }
    $copy
}
function Start-MarbGatewayRegistration([string]$ExpectedSourceCommit,[string]$ExpectedManifestSha256,
    [ValidateRange(10,180)][int]$ReadinessTimeoutSeconds=120) {
    Assert-MarbAdmin
    Assert-MarbHash $ExpectedManifestSha256
    if ($ExpectedSourceCommit -notmatch '^[a-f0-9]{40}$') { throw 'Exact independently reviewed canonical service source commit required.' }
    $paths=Get-MarbPaths
    Assert-MarbPrivateDirectory $paths.State
    Assert-MarbPrivateDirectory $paths.Program
    $hostState=Read-MarbJson $paths.Journal 65536
    if (-not $hostState.installed -or $null -ne $hostState.pending) { throw 'Settled supervisor installation required.' }
    if (Test-Path -LiteralPath $paths.ConfigPending -PathType Leaf) { Restore-MarbHostConfigurationPending $hostState }
    $hostExe=Test-MarbSlot $hostState.active
    $journal=Read-MarbGatewayJournal
    $service=Get-MarbGatewayService
    Assert-MarbGatewayServiceOwned $service $journal
    if ($null -eq $journal -or $null -eq $service -or $journal.phase -notin @('prepared','start-pending','active') -or
        $journal.sourceCommit -ne $ExpectedSourceCommit -or $journal.slot.manifestSha256 -ne $ExpectedManifestSha256) {
        throw 'Gateway registration differs from independently approved source/package.'
    }
    [void](Test-MarbSlot $journal.slot Gateway)
    $ingress=Read-MarbJson (Join-Path $paths.State 'ingress\binding.json') 65536
    $runtime=Read-MarbJson $paths.GatewayRuntime 65536
    if ($runtime.expectedServerId -ne $ingress.expectedServerId -or $runtime.gatewaySid -ne $journal.gatewaySid -or
        $ingress.gatewaySid -ne $journal.gatewaySid) { throw 'Gateway runtime/leaf identity mismatch.' }
    & $hostExe validate-gateway-runtime $paths.GatewayRuntime | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Protected runtime configuration failed verification.' }
    if ($journal.phase -eq 'active' -and $service.State -eq 'Running' -and $service.StartMode -eq 'Auto') {
        $health=Get-MarbGatewayHealth $hostExe
        if ($health.activationReady) {
            Assert-MarbGatewayListeners $journal $ingress
            return [pscustomobject]@{phase='active';coreReady=$true;anonymousDenied=$true;physicalQualified=$false}
        }
        throw 'Active gateway is currently degraded; inspect or explicitly Stop before retrying.'
    }
    if ($journal.phase -in @('start-pending','active')) {
        [void](Stop-MarbGatewayRegistration $journal)
        $journal=Read-MarbGatewayJournal
        $service=Get-MarbGatewayService
    }
    if ($service.State -ne 'Stopped' -or $service.StartMode -ne 'Disabled') { throw 'Gateway must begin stopped and disabled.' }
    $config=Read-MarbJson $paths.Config 65536
    $initial=Get-MarbGatewaySupervisorConfig $config $journal $ingress $false
    # First grant only the designated pipe identity. Keep gateway monitoring
    # disabled if not already configured. This is a durable host transaction.
    [void](Invoke-MarbHostConfigurationChange $hostState $initial $false)
    $journal.phase='start-pending'
    Write-MarbJson $paths.GatewayJournal $journal
    try {
        $service=Get-MarbGatewayService
        Assert-MarbGatewayServiceOwned $service $journal
        $result=Invoke-CimMethod -InputObject $service -MethodName Change -Arguments @{StartMode='Manual'} -OperationTimeoutSec 15
        if ($result.ReturnValue -ne 0) { throw "Gateway SCM manual start configuration failed ($($result.ReturnValue))." }
        Start-Service -Name MarbGateway -ErrorAction Stop
        $controller=Get-Service -Name MarbGateway
        try { $controller.WaitForStatus([ServiceProcess.ServiceControllerStatus]::Running,[TimeSpan]::FromSeconds(30)) }
        finally { $controller.Dispose() }
        $timer=[Diagnostics.Stopwatch]::StartNew()
        $ready=$false
        do {
            $health=Get-MarbGatewayHealth $hostExe
            if ($health.activationReady) {
                Assert-MarbGatewayListeners $journal $ingress
                $ready=$true; break
            }
            $service=Get-MarbGatewayService
            Assert-MarbGatewayServiceOwned $service $journal
            if ($null -eq $service -or $service.State -ne 'Running') { throw 'Canonical gateway stopped before readiness.' }
            Start-Sleep -Seconds 2
        } while ($timer.Elapsed.TotalSeconds -lt $ReadinessTimeoutSeconds)
        if (-not $ready) { throw 'Canonical gateway did not reach pinned runtime-only readiness and anonymous denial.' }
        $monitored=Get-MarbGatewaySupervisorConfig (Read-MarbJson $paths.Config 65536) $journal $ingress $true
        [void](Invoke-MarbHostConfigurationChange $hostState $monitored $false)
        # Revalidate after supervisor restart. SCM automatic startup only after
        # confirmed core readiness; supervisor never races an explicit Stop.
        if (-not (Get-MarbGatewayHealth $hostExe).activationReady) { throw 'Gateway readiness lost during host binding.' }
        Assert-MarbGatewayListeners $journal $ingress
        $sc=Join-Path $env:SystemRoot 'System32\sc.exe'
        & $sc failure MarbGateway reset= 86400 actions= restart/5000/restart/15000/restart/60000 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Gateway SCM recovery configuration failed.' }
        & $sc failureflag MarbGateway 1 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Gateway SCM recovery flag failed.' }
        $service=Get-MarbGatewayService
        Assert-MarbGatewayServiceOwned $service $journal
        $result=Invoke-CimMethod -InputObject $service -MethodName Change -Arguments @{StartMode='Automatic'} -OperationTimeoutSec 15
        if ($result.ReturnValue -ne 0) { throw "Gateway automatic startup configuration failed ($($result.ReturnValue))." }
        $service=Get-MarbGatewayService
        Assert-MarbGatewayServiceOwned $service $journal
        if ($service.State -ne 'Running' -or $service.StartMode -ne 'Auto') { throw 'Gateway automatic registration not confirmed.' }
        $journal.phase='active'
        Write-MarbJson $paths.GatewayJournal $journal
        [pscustomobject]@{phase='active';coreReady=$true;anonymousDenied=$true;physicalQualified=$false}
    } catch {
        $failure=$_
        try { [void](Stop-MarbGatewayRegistration (Read-MarbGatewayJournal)) }
        catch { Write-Warning 'Gateway activation rollback not confirmed; retain journal/data and explicitly stop before retrying.' }
        throw $failure
    }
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
