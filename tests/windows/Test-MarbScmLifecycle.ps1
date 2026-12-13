#Requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory)][string]$HostBuildDirectory,
    [Parameter(Mandatory)][string]$GatewayFixtureCredentialsDirectory,
    [Parameter(Mandatory)][Guid]$GatewayFixtureServerId,
    [string]$CanonicalGatewayBuildDirectory,
    [switch]$CanonicalDatabaseReady)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
# Test only on a disposable GitHub-hosted Windows VM. Do not weaken the
# production Windows 11 preflight or run against a developer's existing install.
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows' -or
    $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Disposable hosted Windows runner required.' }
$repo=Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$deployment=Join-Path $repo 'deployment\windows'
Import-Module (Join-Path $deployment 'Marb.Install.psm1') -Force
Assert-MarbAdmin
$paths=Get-MarbPaths
$fixture=Join-Path ([IO.Path]::GetTempPath()) ('marb-scm-ci-'+[Guid]::NewGuid().ToString('N'))
$dataRoot=Join-Path ([IO.Path]::GetPathRoot($env:SystemRoot)) ('MarbCI-'+[Guid]::NewGuid().ToString('N'))
$created=[Collections.Generic.List[string]]::new()
$slots=[Collections.Generic.List[object]]::new()
$mutex=[Threading.Mutex]::new($false,'Global\MarbInstall.v1')
$locked=$false
$gatewayFixturePrepared=$false
$canonical=[bool]$CanonicalGatewayBuildDirectory
function Check([bool]$Condition,[string]$Message) { if (-not $Condition) { throw $Message } }
function Read-State { Read-MarbJson $paths.Journal 65536 }
function New-TestBundle([string]$Version) {
    $directory=Join-Path $fixture $Version
    [void][IO.Directory]::CreateDirectory($directory)
    $build=(Resolve-Path -LiteralPath $HostBuildDirectory).Path.TrimEnd('\')
    Assert-MarbNoReparse $build
    Check (Test-Path -LiteralPath (Join-Path $build 'Marb.Host.Windows.exe') -PathType Leaf) 'Compiled host apphost missing.'
    foreach ($file in Get-ChildItem -LiteralPath $build -File -Recurse -Force) {
        Assert-MarbNoReparse $file.FullName
        $relative=$file.FullName.Substring($build.Length+1)
        $target=Join-Path $directory $relative
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        Copy-MarbCheckedFile $file.FullName $target (Get-MarbSha $file.FullName) $file.Length
    }
    Copy-Item -LiteralPath (Join-Path $deployment 'Marb.Wsl.Worker.ps1') -Destination $directory
    $inventory=@(Get-ChildItem -LiteralPath $directory -File -Recurse -Force | Sort-Object FullName | ForEach-Object {
        @{path=$_.FullName.Substring($directory.Length+1).Replace('\','/');length=$_.Length;sha256=(Get-MarbSha $_.FullName)}
    })
    $manifestPath=Join-Path $directory 'release.json'
    Write-MarbJson $manifestPath @{schemaVersion=1;hostConfigSchema=1;dataSchema=1;runtime='win-x64';version=$Version;files=$inventory}
    [pscustomobject]@{directory=$directory;sha=(Get-MarbSha $manifestPath)}
}
function New-TestSlot($Bundle) {
    $slot=New-MarbSlot $Bundle.directory $Bundle.sha
    $slots.Add($slot)
    $slot
}
function Assert-Active($Slot) {
    $state=Read-State
    Check ($state.installed -and $null -eq $state.pending -and $state.active.slot -eq $Slot.slot) 'Wrong committed activation slot.'
    Assert-MarbServiceOwned (Get-MarbService) @($Slot)
    $status=Get-MarbStatus (Test-MarbSlot $Slot)
    Check ($status.initialized -and -not $status.ready -and $status.disk.available) 'Host status not truthful for host-only install.'
}
try {
    try { $locked=$mutex.WaitOne([TimeSpan]::FromSeconds(10)) } catch [Threading.AbandonedMutexException] { throw 'Abandoned lifecycle lock on disposable fixture.' }
    Check $locked 'Installer lock unavailable.'
    foreach ($path in @($paths.State,$paths.Program,$dataRoot,$fixture)) {
        if (Test-Path -LiteralPath $path) { throw 'Fixture refuses any existing installation or data root.' }
    }
    if ($null -ne (Get-MarbService) -or $null -ne (Get-MarbWslTask) -or
        [Diagnostics.EventLog]::SourceExists('MarbHost') -or
        $null -ne (Get-CimInstance Win32_Service -Filter "Name='MarbGateway'" -OperationTimeoutSec 15)) {
        throw 'Fixture refuses existing host/gateway service, event source or WSL task.'
    }
    [void](Assert-MarbDataRoot $dataRoot -SkipMinimum)
    [void][IO.Directory]::CreateDirectory($fixture)
    $created.Add($fixture)
    foreach ($path in @($paths.State,$paths.Program)) {
        Initialize-MarbDirectory $path
        $created.Add($path)
    }
    Initialize-MarbDirectory $paths.Slots
    Initialize-MarbDirectory $dataRoot '.marb-data'
    $created.Add($dataRoot)
    $payload=Join-Path $dataRoot 'synthetic-retained.bin'
    [IO.File]::WriteAllBytes($payload,[byte[]](0..255))
    $payloadHash=Get-MarbSha $payload
    Write-MarbJson $paths.Config @{schemaVersion=1;dataRoot=$dataRoot;minimumFreeBytes=0;gameProcessNames=@()
        balancedConcurrency=2;nativeServices=@();healthProbes=@();wslEnabled=$false;gatewaySid=$null}
    Write-MarbJson $paths.Journal @{schemaVersion=1;dataRoot=$dataRoot;installed=$false;active=$null;previous=$null;pending=$null}

    $v1=New-TestBundle '0.1.0-ci.1'
    $v2=New-TestBundle '0.1.0-ci.2'
    $s1=New-TestSlot $v1
    $s2=New-TestSlot $v2
    Write-Output 'SCM_STEP initial activation'
    [void](Invoke-MarbHostSlotActivation (Read-State) $s1 Install $false $false)
    Assert-Active $s1
    Write-Output 'SCM_STEP repeated status connections'
    for ($i=0; $i -lt 12; $i++) {
        $status=Get-MarbStatus (Test-MarbSlot $s1)
        Check $status.initialized 'Repeated pipe status lost initialization.'
    }
    $exe=Test-MarbSlot $s1
    Write-Output 'SCM_STEP persistent profile and upgrade'
    $reply=(& $exe profile paused | ConvertFrom-Json)
    Check ($LASTEXITCODE -eq 0 -and $reply.ok -and $reply.status.policy.requested -eq 'paused') 'Real profile IPC failed.'
    [void](Invoke-MarbHostSlotActivation (Read-State) $s2 Upgrade $false $false)
    Assert-Active $s2
    $status=Get-MarbStatus (Test-MarbSlot $s2)
    Check ($status.policy.requested -eq 'paused') 'Profile not durable across actual SCM upgrade.'
    Check ((Read-State).previous.slot -eq $s1.slot) 'Prior slot not retained.'

    # Public rollback uses the same transaction; the supported-install OS
    # guard remains unchanged and no product engines are used in this fixture.
    Write-Output 'SCM_STEP public rollback'
    & (Join-Path $deployment 'Install-Marb.ps1') -Action Rollback | Out-Null
    Assert-Active $s1
    # Activation after actual service replacement fails the required readiness
    # check, then rolls back to the prior known slot instead of reporting success.
    Write-Output 'SCM_STEP failed readiness rollback'
    $failed=$false
    try { [void](Invoke-MarbHostSlotActivation (Read-State) $s2 Upgrade $true $false 3) }
    catch { if ($_.Exception.Message -notmatch 'readiness') { throw }; $failed=$true }
    Check $failed 'Unready host was committed as a ready upgrade.'
    Assert-Active $s1

    # Simulate durable pending state after a real SCM switch, before final
    # activation commit. Restore the exact old slot using production recovery.
    Write-Output 'SCM_STEP interrupted activation recovery'
    $state=Read-State
    $state.pending=[pscustomobject]@{candidate=$s2;oldActive=$s1;oldPrevious=$state.previous;oldInstalled=$true;requireReady=$false}
    Write-MarbJson $paths.Journal $state
    Set-MarbService $s2 @($s1,$s2)
    Restore-MarbPending (Read-State)
    Assert-Active $s1

    # Damage only a synthetic inactive-on-stop payload. Repair re-stages the
    # exact known manifest rather than mutating the old verified version.
    Write-Output 'SCM_STEP exact-manifest repair'
    Stop-MarbService
    $damaged=Join-Path (Get-MarbSlotPath $s1) 'Marb.Wsl.Worker.ps1'
    [IO.File]::AppendAllText($damaged,'# synthetic CI corruption')
    $rejected=$false
    try { [void](Test-MarbSlot $s1) } catch { $rejected=$true }
    Check $rejected 'Tampered slot accepted.'
    & (Join-Path $deployment 'Install-Marb.ps1') -Action Repair -PackageDirectory $v1.directory -ManifestSha256 $v1.sha | Out-Null
    $repaired=(Read-State).active
    $slots.Add($repaired)
    Check ($repaired.slot -ne $s1.slot -and $repaired.manifestSha256 -eq $v1.sha) 'Repair failed to re-stage exact payload.'
    Assert-Active $repaired
    Check ((Get-MarbSha $payload) -eq $payloadHash) 'Synthetic data changed during activation/repair.'


    # Exercise a persisted host config interruption with the real SCM service,
    # independently of the optional gateway assembly. Recovery is the same
    # production transaction used during gateway and WSL configuration.
    Write-Output 'SCM_STEP interrupted configuration recovery'
    $oldConfig=Read-MarbJson $paths.Config 65536
    $newConfig=($oldConfig | ConvertTo-Json -Depth 20 -Compress | ConvertFrom-Json)
    $newConfig.balancedConcurrency=3
    Write-MarbJson $paths.ConfigPending @{schemaVersion=1;slot=$repaired.slot;manifestSha256=$repaired.manifestSha256
        old=$oldConfig;candidate=$newConfig;priorReady=$false}
    Write-MarbJson $paths.Config $newConfig
    Set-MarbService $repaired @($repaired)
    Restore-MarbHostConfigurationPending (Read-State)
    Check (-not (Test-Path -LiteralPath $paths.ConfigPending) -and (Read-MarbJson $paths.Config).balancedConcurrency -eq $oldConfig.balancedConcurrency) 'Host configuration transaction was not restored.'
    Assert-Active $repaired
    # Exercise the public Repair route with the config missing after an
    # interrupted transaction. Only the validated, journaled old config may
    # be recovered; never synthesize defaults for an existing installation.
    Write-Output 'SCM_STEP missing configuration repair'
    Write-MarbJson $paths.ConfigPending @{schemaVersion=1;slot=$repaired.slot;manifestSha256=$repaired.manifestSha256
        old=$oldConfig;candidate=$newConfig;priorReady=$false}
    Stop-MarbService
    Remove-Item -LiteralPath $paths.Config -ErrorAction Stop
    & (Join-Path $deployment 'Install-Marb.ps1') -Action Repair | Out-Null
    Check (-not (Test-Path -LiteralPath $paths.ConfigPending) -and (Read-MarbJson $paths.Config).balancedConcurrency -eq $oldConfig.balancedConcurrency) 'Missing configuration transaction was not repaired.'
    Assert-Active $repaired

    # Synthetic canonical-package-shaped test double. Actual SCM and virtual
    # account are real; this fixture is deliberately NOT the core gateway.
    Write-Output 'SCM_STEP restricted gateway virtual account'
    $gatewayBundle=Join-Path $fixture 'gateway-fixture'
    [void][IO.Directory]::CreateDirectory($gatewayBundle)
    if ($canonical) {
        # The actual fully composed Marb.Api output, not a copied adapter or
        # a second gateway. CI must have built this exact checkout already.
        $build=(Resolve-Path -LiteralPath $CanonicalGatewayBuildDirectory).Path.TrimEnd('\')
        foreach ($required in @('Marb.Api.exe','Marb.Api.dll','Marb.Api.runtimeconfig.json','Marb.Api.deps.json','Marb.Modules.Networking.Gateway.dll','Marb.Host.Shared.dll')) {
            Check (Test-Path -LiteralPath (Join-Path $build $required) -PathType Leaf) 'Actual composed gateway output incomplete.'
        }
        foreach ($file in Get-ChildItem -LiteralPath $build -File -Recurse -Force) {
            Assert-MarbNoReparse $file.FullName
            $target=Join-Path $gatewayBundle $file.FullName.Substring($build.Length+1)
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            Copy-MarbCheckedFile $file.FullName $target (Get-MarbSha $file.FullName) $file.Length
        }
        Write-Output 'SCM_STEP actual canonical gateway package'
    } else {
        $probeDir=Join-Path $gatewayBundle 'host-probe'
        [void][IO.Directory]::CreateDirectory($probeDir)
        $build=(Resolve-Path -LiteralPath $HostBuildDirectory).Path.TrimEnd('\')
        foreach ($file in Get-ChildItem -LiteralPath $build -File -Recurse -Force) {
            $target=Join-Path $probeDir $file.FullName.Substring($build.Length+1)
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            Copy-MarbCheckedFile $file.FullName $target (Get-MarbSha $file.FullName) $file.Length
        }
        $source=Join-Path $fixture 'GatewayFixture.cs'
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'fixtures\MarbGatewayFixture.cs.txt') -Destination $source
        $framework=Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319'
        $compiler=Join-Path $framework 'csc.exe'
        Check (Test-Path -LiteralPath $compiler -PathType Leaf) 'Windows Framework fixture compiler unavailable.'
        $fixtureExe=Join-Path $gatewayBundle 'Marb.Api.exe'
        # Native Framework csc.rsp already includes System.ServiceProcess.dll.
        # The actual 49155782999 compiler log reports CS1703 when a second
        # explicit GAC reference is supplied. Keep default references only.
        $compilerOutput=@(& $compiler /nologo /target:exe /langversion:5 ("/out:"+$fixtureExe) $source 2>&1)
        $compilerExit=$LASTEXITCODE
        if ($compilerExit -ne 0 -or -not (Test-Path -LiteralPath $fixtureExe -PathType Leaf)) {
            # Only synthetic source and compiler diagnostics, never secrets.
            $compilerOutput | ForEach-Object { Write-Output ([string]$_) }
            throw "Synthetic SCM service build failed (exit $compilerExit)."
        }
        # Synthetic marker entries satisfy the package inventory shape only; the
        # fixture executes its real compiled Framework service, not these files.
        [IO.File]::WriteAllText((Join-Path $gatewayBundle 'Marb.Api.dll'),'synthetic fixture, not core')
        [IO.File]::WriteAllText((Join-Path $gatewayBundle 'Marb.Api.runtimeconfig.json'),'{"fixtureOnly":true}')
        [IO.File]::WriteAllText((Join-Path $gatewayBundle 'Marb.Api.deps.json'),'{"fixtureOnly":true}')

    }
    $sourceCommit=(& git -C $repo rev-parse HEAD | Out-String).Trim()
    Check ($LASTEXITCODE -eq 0 -and $sourceCommit -match '^[a-f0-9]{40}$') 'Cannot identify actual fixture checkout.'
    $inventory=@(Get-ChildItem -LiteralPath $gatewayBundle -File -Recurse -Force | Sort-Object FullName | ForEach-Object {
        @{path=$_.FullName.Substring($gatewayBundle.Length+1).Replace('\','/');length=$_.Length;sha256=(Get-MarbSha $_.FullName)}
    })
    $manifest=Join-Path $gatewayBundle 'release.json'
    Write-MarbJson $manifest @{schemaVersion=1;dataSchema=1;runtime='win-x64';version='0.1.0-ci.gateway'
        bundleKind='gateway';gatewayConfigSchema=1;windowsServiceContract=1;sourceCommit=$sourceCommit
        entryPoint='Marb.Api.exe';files=$inventory}
    $manifestSha=Get-MarbSha $manifest
    $prepared=(& (Join-Path $deployment 'Prepare-MarbGateway.ps1') -Action Prepare -PackageDirectory $gatewayBundle -ManifestSha256 $manifestSha | ConvertFrom-Json)
    $gatewayFixturePrepared=$true
    Check ($prepared.phase -eq 'prepared-disabled' -and -not $prepared.runtimeConfigured) 'Gateway preparation did not remain disabled.'
    $second=(& (Join-Path $deployment 'Prepare-MarbGateway.ps1') -Action Prepare -PackageDirectory $gatewayBundle -ManifestSha256 $manifestSha | ConvertFrom-Json)
    Check ($second.phase -eq 'prepared-disabled' -and $second.gatewaySid -eq $prepared.gatewaySid) 'Gateway prepare is not idempotent.'
    Assert-MarbPrivateDirectory $paths.State
    Assert-MarbPrivateDirectory $paths.Program

    $serverId=$GatewayFixtureServerId
    $binding=(& (Join-Path $deployment 'New-MarbIngressCertificate.ps1') -Origin 'https://127.0.0.1:8443' -BindAddress @('127.0.0.1') -ExpectedServerId $serverId | ConvertFrom-Json)
    Check ($binding.gatewaySid -eq $prepared.gatewaySid -and [Guid]$binding.expectedServerId -eq $serverId) 'Actual ingress provisioning identity differs.'
    $runtime=(& (Join-Path $deployment 'Set-MarbGatewayRuntime.ps1') -ExpectedServerId $serverId -RuntimeConnectionFile (Join-Path $GatewayFixtureCredentialsDirectory 'runtime.txt') -KeyEncryptionPfx (Join-Path $GatewayFixtureCredentialsDirectory 'key.pfx') -KeyEncryptionPasswordFile (Join-Path $GatewayFixtureCredentialsDirectory 'password.txt') -AcknowledgeSeparateKeyEscrow | ConvertFrom-Json)
    Check ($runtime.runtimeConfigured -and $runtime.registration -eq 'prepared-disabled') 'Protected runtime provisioning failed.'
    $hostConfig=Read-MarbJson $paths.Config
    $hostConfig.gatewaySid=$prepared.gatewaySid
    $candidateConfig=Join-Path $fixture 'host-with-gateway.json'
    Write-MarbJson $candidateConfig $hostConfig
    & (Join-Path $deployment 'Set-MarbHostConfiguration.ps1') -ConfigurationPath $candidateConfig | Out-Null
    Import-Module (Join-Path $deployment 'Marb.Gateway.psm1') -Force
    $registration=Get-MarbGatewayService
    Assert-MarbGatewayServiceOwned $registration (Read-MarbGatewayJournal)
    Check ($registration.State -eq 'Stopped' -and $registration.StartMode -eq 'Disabled') 'Preparation unexpectedly started the gateway.'

    if ($canonical) {
        if ($CanonicalDatabaseReady) {
            # Integration owner supplies a disposable, migrated and granted
            # runtime-only PostgreSQL fixture. No DB writes/setup in this host test.
            $activated=(& (Join-Path $deployment 'Prepare-MarbGateway.ps1') -Action Start -ExpectedSourceCommit $sourceCommit -ManifestSha256 $manifestSha -AcknowledgeApprovedTopology | ConvertFrom-Json)
            Check ($activated.coreReady -and $activated.anonymousDenied -and $activated.phase -eq 'active') 'Actual canonical gateway activation not confirmed.'
            $timer=[Diagnostics.Stopwatch]::StartNew()
            do {
                $observed=Get-MarbStatus (Test-MarbSlot $repaired)
                if ($observed.ready) { break }
                Start-Sleep -Milliseconds 500
            } while ($timer.Elapsed.TotalSeconds -lt 30)
            Check $observed.ready 'Actual gateway did not become a healthy supervisor component.'
            & (Join-Path $deployment 'Prepare-MarbGateway.ps1') -Action Stop | Out-Null
            $registration=Get-MarbGatewayService
            Check ($registration.State -eq 'Stopped' -and $registration.StartMode -eq 'Disabled') 'Actual gateway stop failed.'
            $activated=(& (Join-Path $deployment 'Prepare-MarbGateway.ps1') -Action Start -ExpectedSourceCommit $sourceCommit -ManifestSha256 $manifestSha -AcknowledgeApprovedTopology | ConvertFrom-Json)
            Check $activated.coreReady 'Actual gateway restart lost runtime identity or key access.'
            Write-Output 'ACTUAL_MARB_CANONICAL_GATEWAY_READY_PASS: real SCM, pinned TLS, runtime-only ready, anonymous denial, supervisor monitoring, stop/restart.'
        } else {
            # No valid DB on ordinary Windows runner. Prove actual canonical
            # SCM lifetime/virtual token/CNG/key rings/Kestrel and honest outage.
            Set-Service -Name MarbGateway -StartupType Manual
            Start-Service -Name MarbGateway
            $timer=[Diagnostics.Stopwatch]::StartNew()
            $health=$null
            do {
                $health=Get-MarbGatewayHealth (Test-MarbSlot $repaired)
                if ($health.live) { break }
                Start-Sleep -Milliseconds 500
            } while ($timer.Elapsed.TotalSeconds -lt 60)
            Check ($null -ne $health -and $health.live -and -not $health.ready) 'Actual canonical gateway pinned liveness/outage not confirmed.'
            Assert-MarbGatewayListeners (Read-MarbGatewayJournal) (Read-MarbJson (Join-Path $paths.State 'ingress\binding.json') 65536)
            & (Join-Path $deployment 'Prepare-MarbGateway.ps1') -Action Stop | Out-Null
            $failed=$false
            try {
                & (Join-Path $deployment 'Prepare-MarbGateway.ps1') -Action Start -ExpectedSourceCommit $sourceCommit -ManifestSha256 $manifestSha -AcknowledgeApprovedTopology -ReadinessTimeoutSeconds 10 | Out-Null
            } catch {
                if ($_.Exception.Message -notmatch 'readiness') { throw }
                $failed=$true
            }
            Check $failed 'Actual unavailable database was falsely accepted.'
            $registration=Get-MarbGatewayService
            Check ($registration.State -eq 'Stopped' -and $registration.StartMode -eq 'Disabled' -and (Read-MarbGatewayJournal).phase -eq 'prepared') 'Unready canonical gateway was not rolled back to disabled.'
            Write-Output 'ACTUAL_MARB_CANONICAL_GATEWAY_OUTAGE_PASS: real SCM and pinned TLS liveness; unavailable DB rejected, disabled rollback confirmed.'
        }
    } else {
        # Explicit fixture-only activation on disposable CI. This branch
        # does not qualify the actual canonical gateway activation action.
        Set-Service -Name MarbGateway -StartupType Manual
        Start-Service -Name MarbGateway
        $resultPath=Join-Path $paths.GatewayState 'provider-keys\gateway-ci-result.txt'
        $timer=[Diagnostics.Stopwatch]::StartNew()
        while (-not (Test-Path -LiteralPath $resultPath -PathType Leaf) -and $timer.Elapsed.TotalSeconds -lt 60) {
            Start-Sleep -Milliseconds 250
        }
        Check (Test-Path -LiteralPath $resultPath -PathType Leaf) 'Virtual account fixture did not report.'
        $result=[IO.File]::ReadAllText($resultPath)
        if ($result -ne 'PASS') {
            $safe=if ($result -match '^FAIL:[A-Za-z0-9-]+:[A-Za-z0-9_]+$') { $result } else { 'invalid-result' }
            throw "Virtual-account fixture failed ($safe)."
        }

        Write-Output 'ACTUAL_MARB_GATEWAY_ACCOUNT_PASS: disabled registration, idempotent staging, exact service token, denied host/slot writes, real pipe, machine key and escrowed PFX access.'
    }
    & (Join-Path $deployment 'Prepare-MarbGateway.ps1') -Action Remove | Out-Null
    Check ($null -eq (Get-MarbGatewayService) -and (Test-Path -LiteralPath $paths.GatewayRuntime -PathType Leaf)) 'Gateway removal did not retain runtime configuration.'

    Write-Output 'SCM_STEP retained uninstall'
    & (Join-Path $deployment 'Install-Marb.ps1') -Action Uninstall | Out-Null
    Check ($null -eq (Get-MarbService) -and -not (Read-State).installed) 'SCM uninstall not settled.'
    Check ((Get-MarbSha $payload) -eq $payloadHash -and (Test-Path -LiteralPath $paths.Config) -and
        (Test-Path -LiteralPath (Get-MarbSlotPath $s2))) 'Uninstall did not retain data/config/prior version.'
    Write-Output 'ACTUAL_MARB_SCM_LIFECYCLE_PASS: install helper, IPC/profile, upgrade, rollback, failed readiness, pending recovery, repair, retained uninstall.'
} finally {
    try {
        # Only remove exact fixture-owned service; never take over a preexisting
        # service or delete data if SCM ownership/deletion cannot be established.
        if ($created.Contains($paths.State)) {
            # Settle only the owned synthetic gateway registration before host
            # cleanup, including interrupted preparation. Retain state on mismatch.
            Import-Module (Join-Path $deployment 'Marb.Gateway.psm1') -Force
            if ($null -ne (Get-MarbGatewayService)) {
                $gatewayJournal=Read-MarbGatewayJournal
                if ($null -eq $gatewayJournal) { throw 'Unexpected unowned gateway service during fixture cleanup.' }
                [void](Stop-MarbGatewayRegistration $gatewayJournal -Remove)
            }
            # Remove only the exact machine leaf generated by this fixture.
            # A prepared journal records its unique friendly name if creation interrupted.
            $ingressPath=Join-Path $paths.State 'ingress\binding.json'
            $pendingPath=Join-Path $paths.State 'ingress-pending.json'
            $testCerts=@()
            if (Test-Path -LiteralPath $ingressPath -PathType Leaf) {
                $expected=(Read-MarbJson $ingressPath 65536).fingerprint
                $testCerts=@(Get-ChildItem Cert:\LocalMachine\My | Where-Object {
                    $sha=[Security.Cryptography.SHA256]::Create()
                    try { $digest=[BitConverter]::ToString($sha.ComputeHash($_.RawData)).Replace('-','').ToLowerInvariant() }
                    finally { $sha.Dispose() }
                    $_.FriendlyName -like 'Marb local ingress *' -and $digest -eq $expected
                })
            } elseif (Test-Path -LiteralPath $pendingPath -PathType Leaf) {
                $id=(Read-MarbJson $pendingPath 65536).id
                if ($id -notmatch '^[a-f0-9]{32}$') { throw 'Unexpected synthetic certificate journal.' }
                $testCerts=@(Get-ChildItem Cert:\LocalMachine\My | Where-Object FriendlyName -ceq ('Marb local ingress '+$id))
            }
            if ($testCerts.Count -gt 1) { throw 'Ambiguous synthetic certificate cleanup.' }
            foreach ($certificate in $testCerts) {
                Remove-Item -LiteralPath ('Cert:\LocalMachine\My\'+$certificate.Thumbprint) -DeleteKey -ErrorAction Stop
            }
            if (Test-Path -LiteralPath $paths.Journal -PathType Leaf) {
                $saved=Read-State
                $candidate=if ($null -ne $saved.pending) { $saved.pending.candidate } else { $null }
                foreach ($slot in @($saved.active,$saved.previous,$candidate)) {
                    if ($null -ne $slot) { $slots.Add($slot) }
                }
            }
            if ($null -ne (Get-MarbService)) { Remove-MarbService $slots.ToArray() }
            if ([Diagnostics.EventLog]::SourceExists('MarbHost')) { [Diagnostics.EventLog]::DeleteEventSource('MarbHost') }
        }
        for ($i=$created.Count-1; $i -ge 0; $i--) {
            $directory=$created[$i]
            Assert-MarbNoReparse $directory
            if (Test-Path -LiteralPath $directory) { Remove-Item -LiteralPath $directory -Recurse -Force }
        }
    } finally {
        if ($locked) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}
