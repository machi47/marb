#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][PSCredential]$Credential,
    [string]$RootfsTar,[string]$RootfsSha256,[string]$RootfsSource,[string]$RootfsVersion,[string]$RootfsLicense
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1') -Force
Assert-MarbAdmin
$mutex = [Threading.Mutex]::new($false,'Global\MarbInstall.v1')
$locked=$false
function Grant-Directory([string]$Path,[Security.Principal.SecurityIdentifier]$Sid,[string]$Rights) {
    Assert-MarbNoReparse $Path
    $acl = Get-Acl -LiteralPath $Path
    $rule = [Security.AccessControl.FileSystemAccessRule]::new($Sid,$Rights,'ContainerInherit,ObjectInherit','None','Allow')
    $acl.SetAccessRule($rule)
    Set-Acl -LiteralPath $Path -AclObject $acl
}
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
            Assert-MarbHash $RootfsSha256
            if (-not $RootfsTar -or -not $RootfsVersion -or -not $RootfsLicense -or $RootfsSource -notmatch '^https://[^ ]+$') {
                throw 'A verified lane-03 rootfs tar, exact version, HTTPS provenance, license and trusted SHA-256 are required.'
            }
            Assert-MarbNoReparse $RootfsTar
            $file=Get-Item -LiteralPath $RootfsTar
            if ($file.PSIsContainer -or $file.Length -le 0 -or $file.Length -gt 8GB) { throw 'Invalid rootfs artifact size.' }
            if ((Get-MarbSha $RootfsTar) -ne $RootfsSha256) { throw 'Rootfs digest mismatch.' }
            $wslRoot=Join-Path $state.dataRoot 'wsl'
            Initialize-MarbDirectory $wslRoot
            $seed=Join-Path $wslRoot 'seed'
            $runtime=Join-Path $wslRoot 'runtime'
            Initialize-MarbDirectory $seed
            Initialize-MarbDirectory $runtime
            Initialize-MarbDirectory $paths.WslControl
            Initialize-MarbDirectory $paths.WslStatus
            $seedPath=Join-Path $seed 'rootfs.tar'
            if (Test-Path -LiteralPath $seedPath) {
                if ((Get-MarbSha $seedPath) -ne $RootfsSha256) { throw 'Existing seed differs; no overwrite.' }
            } else { Copy-MarbCheckedFile $RootfsTar $seedPath $RootfsSha256 $file.Length }
            $config=[pscustomobject]@{
                schemaVersion=1;accountSid=$user.SID.Value;accountName=$qualified
                rootfsPath=$seedPath;rootfsSha256=$RootfsSha256.ToLowerInvariant();rootfsSource=$RootfsSource
                rootfsVersion=$RootfsVersion;rootfsLicense=$RootfsLicense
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
    Grant-Directory $seedRoot $user.SID 'ReadAndExecute'
    Grant-Directory $runtimeRoot $user.SID 'Modify'
    Grant-Directory $paths.WslControl $user.SID 'ReadAndExecute'
    Grant-Directory $paths.WslStatus $user.SID 'Modify'
    Grant-Directory (Get-MarbSlotPath $state.active) $user.SID 'ReadAndExecute'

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
    Enable-ScheduledTask -InputObject $task -ErrorAction Stop | Out-Null
    if (Test-Path -LiteralPath $stopPath -PathType Leaf) { Remove-Item -LiteralPath $stopPath -ErrorAction Stop }
    Start-ScheduledTask -TaskName 'MarbWslRuntime' -TaskPath '\' -ErrorAction Stop
    $hostConfig = Read-MarbJson $paths.Config
    $hostConfig.wslEnabled=$true
    Write-MarbJson $paths.Config $hostConfig
    Set-MarbService $state.active @($state.active)
    [void](Wait-MarbHost $state.active $false)
    Write-Output 'WSL task registered and started. Import, service readiness and cold boot remain to be verified; inspect host status.'
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
