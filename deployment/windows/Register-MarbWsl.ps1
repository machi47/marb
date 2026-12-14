#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][PSCredential]$Credential,
    [string]$RootfsTar,[string]$RootfsSha256,[string]$RootfsManifest,[string]$RootfsManifestSha256,
    [string]$RootfsSource,[string]$RootfsVersion,[string]$RootfsLicense
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1') -Force
Assert-MarbAdmin
$mutex = [Threading.Mutex]::new($false,'Global\MarbInstall.v1')
$locked=$false
try {
    try { $locked=$mutex.WaitOne([TimeSpan]::FromSeconds(10)) } catch [Threading.AbandonedMutexException] { $locked=$true }
    if (-not $locked) { throw 'Another lifecycle operation is active.' }
    $p = Get-MarbPreflight
    if (-not $p.supportedWindows -or -not $p.x64 -or -not $p.wslExecutable -or
        @($p.wslFeatures | Where-Object state -ne 'Enabled').Count -ne 0 -or $p.pendingReboot) {
        throw 'WSL prerequisites not ready. Enable features explicitly and reboot if required; install approved WSL release.'
    }
    $paths = Get-MarbPaths
    Assert-MarbPrivateDirectory $paths.State
    Assert-MarbPrivateDirectory $paths.Program
    Assert-MarbPrivateDirectory $paths.Slots
    $state = Read-MarbJson $paths.Journal
    if (-not $state.installed -or $null -ne $state.pending) { throw 'A settled host installation is required.' }
    Assert-MarbPrivateDirectory $state.dataRoot
    if (Test-Path -LiteralPath $paths.ConfigPending -PathType Leaf) { Restore-MarbHostConfigurationPending $state }
    [void](Test-MarbSlot $state.active)
    $worker = Join-Path (Get-MarbSlotPath $state.active) 'Marb.Wsl.Worker.ps1'
    $name = $Credential.UserName
    if ($name.Contains('\')) {
        $parts = $name.Split('\')
        if ($parts.Count -ne 2 -or $parts[0] -notin @('.',$env:COMPUTERNAME)) { throw 'Use a dedicated local account, not a domain identity.' }
        $name=$parts[1]
    }
    $user = Get-LocalUser -Name $name
    if (-not $user.Enabled -or $user.SID.Value -match '-(500|501|503|504)$') { throw 'Use an enabled dedicated standard local account.' }
    $adminGroup = Get-LocalGroup -SID ([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
    if (@(Get-LocalGroupMember -Group $adminGroup | Where-Object { $_.SID.Value -eq $user.SID.Value }).Count -ne 0) {
        throw 'The runtime account must not be an administrator.'
    }
    $qualified = "$env:COMPUTERNAME\$($user.Name)"
    $journal=Read-MarbWslBinding $paths
    $oldTask=Get-MarbWslTask
    if ($null -ne $oldTask) { [void](Resolve-MarbWslTaskBinding $oldTask $journal) }
    elseif ($null -ne $journal.active) { throw 'Existing owned task missing; resolve locally before re-registering.' }

    $existing=if ($null -ne $journal.pending) { $journal.pending } else { $journal.active }
    if ($null -ne $existing) {
        if ($existing.accountSid -ne $user.SID.Value) { throw 'Changing WSL owner requires a separate verified migration.' }
        if ($RootfsSha256 -and $RootfsSha256 -ne $existing.rootfsSha256) { throw 'Existing distro seed is immutable; no implicit Linux upgrade.' }
        if ($RootfsTar -or $RootfsManifest -or $RootfsManifestSha256) {
            if (-not $existing.PSObject.Properties['seedManifestSha256'] -or -not $RootfsManifest -or
                $RootfsManifestSha256 -ne $existing.seedManifestSha256) { throw 'Existing seed provenance is immutable; no implicit import or upgrade.' }
            [void](Get-MarbWslSeedManifest $RootfsManifest $RootfsManifestSha256 $RootfsTar)
        }
    }
    if ($null -ne $journal.pending) {
        # Resume the exact prepared binding, not a newly invented candidate. No password is journaled.
        $config=$journal.pending
        if ($config.slot.slot -ne $state.active.slot -or $config.slot.manifestSha256 -ne $state.active.manifestSha256) {
            throw 'Pending WSL binding targets a different host slot; restore that slot before resuming.'
        }
    } else {
        if ($null -ne $existing) {
            # Round-trip to a distinct object; never mutate the active binding in memory.
            $config=($existing | ConvertTo-Json -Depth 20 -Compress | ConvertFrom-Json)
        } else {
            if (-not $RootfsTar -or -not $RootfsManifest -or -not $RootfsManifestSha256 -or
                -not $RootfsVersion -or -not $RootfsLicense -or $RootfsSource -notmatch '^https://[^ ]+$') {
                throw 'New imports require lane-03 rootfs.tar, independently approved manifest.json digest, exact version, HTTPS provenance and license.'
            }
            $approved=Get-MarbWslSeedManifest $RootfsManifest $RootfsManifestSha256 $RootfsTar
            if ($RootfsSha256 -and $RootfsSha256 -ne $approved.manifest.rootfsSha256) {
                throw 'Explicit rootfs digest differs from approved manifest.'
            }
            $RootfsSha256=[string]$approved.manifest.rootfsSha256
            $wslRoot=Join-Path $state.dataRoot 'wsl'
            Initialize-MarbDirectory $wslRoot
            $seed=Join-Path $wslRoot 'seed'
            $runtime=Join-Path $wslRoot 'runtime'
            Initialize-MarbDirectory $seed
            Initialize-MarbDirectory $runtime
            Initialize-MarbDirectory $paths.WslControl
            Initialize-MarbDirectory $paths.WslStatus
            $seedPath=Join-Path $seed 'rootfs.tar'
            $seedManifestPath=Join-Path $seed 'manifest.json'
            Copy-MarbWslSeedFile $RootfsManifest $seedManifestPath $approved.manifestSha256 $approved.manifestBytes
            Copy-MarbWslSeedFile $RootfsTar $seedPath $RootfsSha256 $approved.manifest.rootfsBytes
            [void](Get-MarbWslSeedManifest $seedManifestPath $approved.manifestSha256)
            $config=[pscustomobject]@{
                schemaVersion=1;accountSid=$user.SID.Value;accountName=$qualified
                rootfsPath=$seedPath;rootfsSha256=$RootfsSha256.ToLowerInvariant();rootfsSource=$RootfsSource
                rootfsVersion=$RootfsVersion;rootfsLicense=$RootfsLicense
                seedManifestPath=$seedManifestPath;seedManifestSha256=$approved.manifestSha256;rootfsBytes=[long]$approved.manifest.rootfsBytes
                installPath=(Join-Path $runtime 'distribution');statusPath=$paths.WslStatus
                taskExecutable='';taskArguments=''
            }
        }
        $config | Add-Member -NotePropertyName bindingId -NotePropertyValue ([Guid]::NewGuid().ToString('N')) -Force
        $config | Add-Member -NotePropertyName slot -NotePropertyValue $state.active -Force
        $config.accountName=$qualified
        $config.taskExecutable=Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $candidatePath=Join-Path $paths.WslControl ("worker."+$config.bindingId+".json")
        $config.taskArguments='-NoLogo -NoProfile -NonInteractive -File "'+$worker+'" -ConfigPath "'+$candidatePath+'"'
        Assert-MarbWslIdentity $config
        if ($null -ne $journal.active) { Assert-MarbWslSameRuntime $journal.active $config }
        $journal.pending=$config
        # Commit the prepared journal BEFORE delegating directories or changing a task.
        Write-MarbJson $paths.WslBinding $journal
    }
    $configPath=Join-Path $paths.WslControl ("worker."+$config.bindingId+".json")
    $powershell=Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $taskArgs='-NoLogo -NoProfile -NonInteractive -File "'+$worker+'" -ConfigPath "'+$configPath+'"'
    if ($config.taskExecutable -ne $powershell -or $config.taskArguments -cne $taskArgs -or
        $config.statusPath -ne $paths.WslStatus -or $config.installPath -ne (Join-Path $state.dataRoot 'wsl\runtime\distribution') -or
        $config.rootfsPath -ne (Join-Path $state.dataRoot 'wsl\seed\rootfs.tar')) {
        throw 'Pending binding does not match the protected host installation.'
    }
    $runtimeRoot = [IO.Path]::GetDirectoryName($config.installPath)
    $seedRoot = [IO.Path]::GetDirectoryName($config.rootfsPath)
    foreach ($dir in @($runtimeRoot,$seedRoot,$paths.WslControl,$paths.WslStatus)) { Assert-MarbNoReparse $dir }
    if ($config.PSObject.Properties['seedManifestSha256']) {
        $approved=Get-MarbWslSeedManifest $config.seedManifestPath $config.seedManifestSha256
        if ($approved.manifest.rootfsSha256 -ne $config.rootfsSha256 -or $approved.manifest.rootfsBytes -ne $config.rootfsBytes) {
            throw 'Stored seed manifest differs from the immutable WSL binding.'
        }
    } else {
        Write-Warning 'Retaining existing legacy seed without a lane-03 manifest; no new manifestless imports or implicit migration.'
    }
    Set-MarbDelegatedDirectory $seedRoot $user.SID 'ReadAndExecute'
    Set-MarbDelegatedDirectory $runtimeRoot $user.SID 'Modify'
    Set-MarbDelegatedDirectory $paths.WslControl $user.SID 'ReadAndExecute'
    Set-MarbDelegatedDirectory $paths.WslStatus $user.SID 'Modify'
    Set-MarbDelegatedDirectory (Get-MarbSlotPath $state.active) $user.SID 'ReadAndExecute'

    # Candidate file is immutable, even when resuming after a power loss.
    if (Test-Path -LiteralPath $configPath -PathType Leaf) {
        $saved=Read-MarbJson $configPath 65536
        if (($saved | ConvertTo-Json -Depth 20 -Compress) -cne ($config | ConvertTo-Json -Depth 20 -Compress)) {
            throw 'Pending worker configuration changed.'
        }
    } else { Write-MarbJson $configPath $config }

    # Stop whichever exact old/new task actually exists. The stop sentinel stays in
    # place throughout registration. Never force-terminate a task or delete a distro.
    if ($null -ne (Get-MarbWslTask)) { Request-MarbWslStop }
    elseif ($null -ne $journal.active) { throw 'Owned task disappeared before replacement.' }
    $stopPath=Join-Path $paths.WslControl 'stop.json'
    if (-not (Test-Path -LiteralPath $stopPath -PathType Leaf)) {
        Write-MarbJson $stopPath @{nonce=[Guid]::NewGuid().ToString('N')}
    }
    $action=New-ScheduledTaskAction -Execute $powershell -Argument $taskArgs
    $trigger=@((New-ScheduledTaskTrigger -AtStartup),(New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(5) -RepetitionInterval ([TimeSpan]::FromMinutes(5))))
    $settings=New-ScheduledTaskSettingsSet -Disable -StartWhenAvailable -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval ([TimeSpan]::FromMinutes(1))
    $secret=[Runtime.InteropServices.Marshal]::SecureStringToBSTR($Credential.Password)
    try {
        $password=[Runtime.InteropServices.Marshal]::PtrToStringBSTR($secret)
        Register-ScheduledTask -TaskName 'MarbWslRuntime' -TaskPath '\' -Action $action -Trigger $trigger -Settings $settings -User $qualified -Password $password -RunLevel Limited -Force -ErrorAction Stop | Out-Null
    } finally {
        $password=$null
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($secret)
    }
    $task=Get-MarbWslTask
    if ($null -eq $task -or [string]$task.State -ne 'Disabled' -or (Get-MarbWslInstanceCount) -ne 0) {
        throw 'Replacement WSL task is not confirmed disabled and quiescent.'
    }
    $matched=Resolve-MarbWslTaskBinding $task $journal
    if ($matched.taskArguments -cne $config.taskArguments) { throw 'Task Scheduler did not register the exact candidate.' }
    # Commit before enabling or removing the stop sentinel. On interruption the
    # journal recognizes either the prior task or the new one; rerun with the same account.
    $journal.active=$config
    $journal.pending=$null
    Write-MarbJson $paths.WslBinding $journal
    if (Test-Path -LiteralPath $stopPath -PathType Leaf) { Remove-Item -LiteralPath $stopPath -ErrorAction Stop }
    Enable-ScheduledTask -InputObject $task -ErrorAction Stop | Out-Null
    Start-ScheduledTask -TaskName 'MarbWslRuntime' -TaskPath '\' -ErrorAction Stop
    $hostConfig = Read-MarbJson $paths.Config
    $hostConfig.wslEnabled=$true
    [void](Invoke-MarbHostConfigurationChange $state $hostConfig $false -AllowWslChange)
    Write-Output 'WSL task registered and started. Import, service readiness and cold boot remain to be verified; inspect host status.'
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
