#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$EvidenceManifest,
    [Parameter(Mandatory)][string]$EvidenceSha256,
    [Parameter(Mandatory)][string]$GatewayArchive,
    [Parameter(Mandatory)][string]$ExpectedSourceCommit,
    [Parameter(Mandatory)][string]$Version,
    [switch]$AcknowledgeReviewedUnsignedDevelopmentPackage
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'Marb.Package.psm1') -Force
Assert-MarbAdmin
if (-not $AcknowledgeReviewedUnsignedDevelopmentPackage) {
    throw 'Explicit independent evidence/source/Windows service contract review and unsigned development acknowledgement required.'
}
$paths=Get-MarbPaths
$mutex=[Threading.Mutex]::new($false,'Global\MarbInstall.v1')
$locked=$false
try {
    try { $locked=$mutex.WaitOne([TimeSpan]::FromSeconds(10)) } catch [Threading.AbandonedMutexException] { throw 'Abandoned installer lock; inspect and recover before import.' }
    if (-not $locked) { throw 'Another lifecycle operation is active.' }
    Assert-MarbPrivateDirectory $paths.State
    Assert-MarbPrivateDirectory $paths.Program
    $state=Read-MarbJson $paths.Journal 65536
    if (-not $state.installed -or $null -ne $state.pending) { throw 'Settled supervisor installation required.' }
    [void](Test-MarbSlot $state.active)
    $root=Join-Path $paths.Program 'gateway-imports'
    Initialize-MarbDirectory $root
    $stage=Join-Path $root ([Guid]::NewGuid().ToString('N'))
    Initialize-MarbDirectory $stage
    # Failed stages remain inert and never become a prepared service.
    Convert-MarbGatewayDevelopmentEvidence $EvidenceManifest $EvidenceSha256 $GatewayArchive $ExpectedSourceCommit $Version $stage | ConvertTo-Json -Depth 6
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
