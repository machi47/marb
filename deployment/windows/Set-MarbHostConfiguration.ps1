#Requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ConfigurationPath,[switch]$RequireReady)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1') -Force
Assert-MarbAdmin
$mutex=[Threading.Mutex]::new($false,'Global\MarbInstall.v1')
$locked=$false
try {
    try { $locked=$mutex.WaitOne([TimeSpan]::FromSeconds(10)) } catch [Threading.AbandonedMutexException] { $locked=$true }
    if (-not $locked) { throw 'Another lifecycle operation is active.' }
    $paths=Get-MarbPaths
    Assert-MarbPrivateDirectory $paths.State
    Assert-MarbPrivateDirectory $paths.Program
    $state=Read-MarbJson $paths.Journal
    if (-not $state.installed -or $null -ne $state.pending) { throw 'Settled installation required.' }
    if (Test-Path -LiteralPath $paths.ConfigPending -PathType Leaf) { Restore-MarbHostConfigurationPending $state }
    $new=Read-MarbJson $ConfigurationPath 65536
    Invoke-MarbHostConfigurationChange $state $new $RequireReady.IsPresent | ConvertTo-Json -Depth 10

} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
