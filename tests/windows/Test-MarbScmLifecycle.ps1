#Requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory)][string]$HostBuildDirectory)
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
        [Diagnostics.EventLog]::SourceExists('MarbHost')) { throw 'Fixture refuses existing host service, event source or WSL task.' }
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
