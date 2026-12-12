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
    $configPath = Join-Path $paths.WslControl 'worker.json'
    $oldTask = Get-ScheduledTask -TaskName 'MarbWslRuntime' -TaskPath '\' -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $configPath -PathType Leaf) {
        $old = Read-MarbJson $configPath
        if ($old.accountSid -ne $user.SID.Value) { throw 'Changing WSL owner requires a separate verified migration.' }
        if ($RootfsSha256 -and $RootfsSha256 -ne $old.rootfsSha256) { throw 'Existing distro seed is immutable; no implicit Linux upgrade.' }
        if ($null -ne $oldTask) { Request-MarbWslStop }
        $config = $old
    } else {
        if ($null -ne $oldTask) { throw 'Unowned task with MarbWslRuntime name exists.' }
        Assert-MarbHash $RootfsSha256
        if (-not $RootfsTar -or -not $RootfsVersion -or -not $RootfsLicense -or $RootfsSource -notmatch '^https://[^ ]+$') {
            throw 'A verified lane-03 rootfs tar, exact version, HTTPS provenance, license and trusted SHA-256 are required.'
        }
        Assert-MarbNoReparse $RootfsTar
        $file = Get-Item -LiteralPath $RootfsTar
        if ($file.PSIsContainer -or $file.Length -le 0 -or $file.Length -gt 8GB) { throw 'Invalid rootfs artifact size.' }
        if ((Get-MarbSha $RootfsTar) -ne $RootfsSha256) { throw 'Rootfs digest mismatch.' }
        $wslRoot = Join-Path $state.dataRoot 'wsl'
        Initialize-MarbDirectory $wslRoot
        $seed = Join-Path $wslRoot 'seed'
        $runtime = Join-Path $wslRoot 'runtime'
        Initialize-MarbDirectory $seed
        Initialize-MarbDirectory $runtime
        Initialize-MarbDirectory $paths.WslControl
        Initialize-MarbDirectory $paths.WslStatus
        $seedPath = Join-Path $seed 'rootfs.tar'
        if (Test-Path -LiteralPath $seedPath) {
            if ((Get-MarbSha $seedPath) -ne $RootfsSha256) { throw 'Existing seed differs; no overwrite.' }
        } else { Copy-MarbCheckedFile $RootfsTar $seedPath $RootfsSha256 $file.Length }
        $config = [pscustomobject]@{
            schemaVersion=1; accountSid=$user.SID.Value; accountName=$qualified
            rootfsPath=$seedPath; rootfsSha256=$RootfsSha256.ToLowerInvariant(); rootfsSource=$RootfsSource
            rootfsVersion=$RootfsVersion; rootfsLicense=$RootfsLicense
            installPath=(Join-Path $runtime 'distribution'); statusPath=$paths.WslStatus
            taskExecutable=''; taskArguments=''
        }
    }
    $runtimeRoot = [IO.Path]::GetDirectoryName($config.installPath)
    $seedRoot = [IO.Path]::GetDirectoryName($config.rootfsPath)
    foreach ($dir in @($runtimeRoot,$seedRoot,$paths.WslControl,$paths.WslStatus)) { Assert-MarbNoReparse $dir }
    Grant-Directory $seedRoot $user.SID 'ReadAndExecute'
    Grant-Directory $runtimeRoot $user.SID 'Modify'
    Grant-Directory $paths.WslControl $user.SID 'ReadAndExecute'
    Grant-Directory $paths.WslStatus $user.SID 'Modify'
    Grant-Directory (Get-MarbSlotPath $state.active) $user.SID 'ReadAndExecute'

    $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $taskArgs = '-NoLogo -NoProfile -NonInteractive -File "' + $worker + '" -ConfigPath "' + $configPath + '"'
    $config.taskExecutable=$powershell; $config.taskArguments=$taskArgs
    Write-MarbJson $configPath $config
    $action = New-ScheduledTaskAction -Execute $powershell -Argument $taskArgs
    $trigger = @((New-ScheduledTaskTrigger -AtStartup),(New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(5) -RepetitionInterval ([TimeSpan]::FromMinutes(5))))
    $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval ([TimeSpan]::FromMinutes(1))
    $secret = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Credential.Password)
    try {
        $password = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($secret)
        Register-ScheduledTask -TaskName 'MarbWslRuntime' -TaskPath '\' -Action $action -Trigger $trigger -Settings $settings -User $qualified -Password $password -RunLevel Limited -Force | Out-Null
    } finally {
        $password=$null
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($secret)
    }
    $task = Get-ScheduledTask -TaskName 'MarbWslRuntime' -TaskPath '\'
    if ([string]$task.Principal.LogonType -ne 'Password' -or [string]$task.Principal.RunLevel -ne 'Limited') {
        throw 'Task Scheduler did not preserve the required noninteractive password-logon settings.'
    }
    $stopPath = Join-Path $paths.WslControl 'stop.json'
    if (Test-Path -LiteralPath $stopPath) { Remove-Item -LiteralPath $stopPath }
    Enable-ScheduledTask -InputObject $task | Out-Null
    Start-ScheduledTask -TaskName 'MarbWslRuntime' -TaskPath '\'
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
