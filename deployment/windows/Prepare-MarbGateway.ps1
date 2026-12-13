#Requires -Version 5.1
[CmdletBinding()]
param([ValidateSet('Prepare','Inspect','Start','Stop','Remove')][string]$Action='Inspect',
    [string]$PackageDirectory,[string]$ManifestSha256,[string]$ExpectedSourceCommit,
    [switch]$AcknowledgeApprovedTopology,[ValidateRange(10,180)][int]$ReadinessTimeoutSeconds=120)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'Marb.Gateway.psm1') -Force
Assert-MarbAdmin
$paths=Get-MarbPaths
$mutex=[Threading.Mutex]::new($false,'Global\MarbInstall.v1')
$locked=$false
try {
    try { $locked=$mutex.WaitOne([TimeSpan]::FromSeconds(10)) } catch [Threading.AbandonedMutexException] { $locked=$true }
    if (-not $locked) { throw 'Another lifecycle operation is active.' }
    Assert-MarbPrivateDirectory $paths.State
    Assert-MarbPrivateDirectory $paths.Program
    switch ($Action) {
        'Prepare' {
            if (-not $PackageDirectory -or -not $ManifestSha256) { throw 'Approved gateway bundle and trusted manifest digest required.' }
            Prepare-MarbGatewayRegistration $PackageDirectory $ManifestSha256 | ConvertTo-Json -Depth 6
        }
        'Inspect' {
            $journal=Read-MarbGatewayJournal
            $service=Get-MarbGatewayService
            Assert-MarbGatewayServiceOwned $service $journal
            [pscustomobject]@{phase=$(if ($null -eq $journal) {'not-prepared'} else {$journal.phase})
                registered=($null -ne $service);state=$(if ($null -ne $service) {[string]$service.State} else {'absent'})
                runtimeConfigured=(Test-Path -LiteralPath $paths.GatewayRuntime -PathType Leaf)} | ConvertTo-Json
        }
        'Start' {
            if (-not $AcknowledgeApprovedTopology -or -not $ExpectedSourceCommit -or -not $ManifestSha256) {
                throw 'Explicit approved private topology, canonical source commit and trusted gateway manifest digest required.'
            }
            Start-MarbGatewayRegistration $ExpectedSourceCommit $ManifestSha256 $ReadinessTimeoutSeconds | ConvertTo-Json -Depth 6
        }
        'Stop' { Stop-MarbGatewayRegistration (Read-MarbGatewayJournal) | ConvertTo-Json }
        'Remove' { Stop-MarbGatewayRegistration (Read-MarbGatewayJournal) -Remove | ConvertTo-Json }
    }
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
