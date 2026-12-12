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
    $exe=Test-MarbSlot $state.active
    $old=Read-MarbJson $paths.Config 65536
    $new=Read-MarbJson $ConfigurationPath 65536
    if ($new.dataRoot -ne $state.dataRoot -or $new.schemaVersion -ne 1 -or $new.wslEnabled -ne $old.wslEnabled) {
        throw 'Cannot change data location, schema or WSL ownership through config editing.'
    }
    $candidate=Join-Path $paths.State ("host." + [Guid]::NewGuid().ToString('N') + '.json')
    try {
        Write-MarbJson $candidate $new
        & $exe validate-config $candidate | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Host rejected configuration.' }
        $wasReady=$false
        try { $wasReady=[bool](Get-MarbStatus $exe).ready } catch {}
        Write-MarbJson $paths.Config $new
        try {
            Set-MarbService $state.active @($state.active)
            Wait-MarbHost $state.active ($RequireReady.IsPresent -or $wasReady) | ConvertTo-Json -Depth 10
        } catch {
            $failure=$_
            Write-MarbJson $paths.Config $old
            Set-MarbService $state.active @($state.active)
            throw $failure
        }
    } finally { if (Test-Path -LiteralPath $candidate) { Remove-Item -LiteralPath $candidate } }
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
