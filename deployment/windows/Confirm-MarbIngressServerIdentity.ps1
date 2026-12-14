#Requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory)][Guid]$ExpectedServerId,[Parameter(Mandatory)][string]$ExpectedFingerprint)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1') -Force
Assert-MarbAdmin
Assert-MarbHash $ExpectedFingerprint
if ($ExpectedServerId -eq [Guid]::Empty) { throw 'Nonempty canonical core UUID required.' }
$paths=Get-MarbPaths
$mutex=[Threading.Mutex]::new($false,'Global\MarbInstall.v1')
$locked=$false
try {
    try { $locked=$mutex.WaitOne([TimeSpan]::FromSeconds(10)) } catch [Threading.AbandonedMutexException] { $locked=$true }
    if (-not $locked) { throw 'Another lifecycle operation is active.' }
    Assert-MarbPrivateDirectory $paths.State
    $state=Read-MarbJson $paths.Journal
    if (-not $state.installed -or $null -ne $state.pending) { throw 'Settled host installation required.' }
    $exe=Test-MarbSlot $state.active
    $path=Join-Path $paths.State 'ingress\binding.json'
    $binding=Read-MarbJson $path 65536
    if ($binding.fingerprint -ne $ExpectedFingerprint) { throw 'Ingress leaf differs; no identity change.' }
    if ($null -ne $binding.expectedServerId) {
        if ([Guid]$binding.expectedServerId -ne $ExpectedServerId) { throw 'Established canonical UUID cannot be replaced implicitly.' }
        $binding | ConvertTo-Json -Depth 6
        return
    }
    # Operator supplies canonical UUID from independently authenticated first setup.
    # This script does not mint a server ID or accept an untrusted discovery result.
    $binding.expectedServerId=$ExpectedServerId.ToString()
    $candidate=Join-Path $paths.State ('ingress-confirm-'+[Guid]::NewGuid().ToString('N')+'.json')
    try {
        Write-MarbJson $candidate $binding
        & $exe validate-ingress $candidate | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Canonical binding validation failed.' }
        Write-MarbJson $path $binding
        Write-Output 'Canonical UUID pinned. Restart the verified gateway through its own lifecycle; no certificate rotation performed.'
    } finally { if (Test-Path -LiteralPath $candidate -PathType Leaf) { Remove-Item -LiteralPath $candidate } }
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
