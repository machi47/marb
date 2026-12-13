#Requires -Version 5.1
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1') -Force
Assert-MarbAdmin
$paths=Get-MarbPaths
$mutex=[Threading.Mutex]::new($false,'Global\MarbInstall.v1')
$locked=$false
try {
    try { $locked=$mutex.WaitOne([TimeSpan]::FromSeconds(10)) } catch [Threading.AbandonedMutexException] { $locked=$true }
    if (-not $locked) { throw 'Another lifecycle operation is active.' }
    Assert-MarbPrivateDirectory $paths.State
    $journal=Read-MarbWslBinding $paths
    if ($null -eq $journal.pending) { Write-Output 'No interrupted WSL binding to resolve.'; return }
    $task=Get-MarbWslTask
    if ($null -eq $task) { throw 'Task missing; cannot certify quiescence. Keep journal and data for local recovery.' }
    $matched=Resolve-MarbWslTaskBinding $task $journal
    Request-MarbWslStop
    $task=Get-MarbWslTask
    if ($null -eq $task -or [string]$task.State -ne 'Disabled' -or (Get-MarbWslInstanceCount) -ne 0) {
        throw 'Task quiescence not confirmed.'
    }
    $actual=Resolve-MarbWslTaskBinding $task $journal
    if ($actual.taskArguments -cne $matched.taskArguments) { throw 'Task changed during recovery.' }
    # Retain whichever exact binding actually exists, with the stop sentinel
    # still present. No credential or healthy supervisor executable is needed.
    # Host repair can now proceed; Register-MarbWsl later binds the repaired slot.
    $journal.active=$actual
    $journal.pending=$null
    Write-MarbJson $paths.WslBinding $journal
    Write-Output 'Interrupted binding settled to the confirmed disabled task. WSL data and old configs retained; run host Repair or re-register explicitly.'
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
