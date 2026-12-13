#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][Guid]$ExpectedServerId,
    [Parameter(Mandatory)][string]$RuntimeConnectionFile,
    [Parameter(Mandatory)][string]$KeyEncryptionPfx,
    [Parameter(Mandatory)][string]$KeyEncryptionPasswordFile,
    [switch]$AcknowledgeSeparateKeyEscrow
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'Marb.Gateway.psm1') -Force
Assert-MarbAdmin
if ($ExpectedServerId -eq [Guid]::Empty -or -not $AcknowledgeSeparateKeyEscrow) {
    throw 'Authenticated canonical UUID and explicit acknowledgement of separate protected encryption-key escrow required.'
}
$paths=Get-MarbPaths
$mutex=[Threading.Mutex]::new($false,'Global\MarbInstall.v1')
$locked=$false
try {
    try { $locked=$mutex.WaitOne([TimeSpan]::FromSeconds(10)) } catch [Threading.AbandonedMutexException] { $locked=$true }
    if (-not $locked) { throw 'Another lifecycle operation is active.' }
    Assert-MarbPrivateDirectory $paths.State
    Assert-MarbPrivateDirectory $paths.Program
    $hostState=Read-MarbJson $paths.Journal 65536
    if (-not $hostState.installed -or $null -ne $hostState.pending) { throw 'Settled native supervisor required.' }
    $exe=Test-MarbSlot $hostState.active
    $journal=Read-MarbGatewayJournal
    $service=Get-MarbGatewayService
    Assert-MarbGatewayServiceOwned $service $journal
    if ($null -eq $journal -or $journal.phase -ne 'prepared' -or $null -eq $service -or
        $service.State -ne 'Stopped' -or $service.StartMode -ne 'Disabled') { throw 'Prepared disabled gateway required.' }
    [void](Test-MarbSlot $journal.slot Gateway)
    $ingressPath=Join-Path $paths.State 'ingress\binding.json'
    $ingress=Read-MarbJson $ingressPath 65536
    if ($null -eq $ingress.expectedServerId -or [Guid]$ingress.expectedServerId -ne $ExpectedServerId -or
        $ingress.gatewaySid -ne $journal.gatewaySid) { throw 'Existing approved TLS leaf must be pinned to the exact canonical UUID and service account.' }
    Initialize-MarbGatewayDirectory $paths.GatewayState 'ReadAndExecute'
    foreach ($name in @('secrets','provider-keys','locator-keys')) {
        Initialize-MarbGatewayDirectory (Join-Path $paths.GatewayState $name) $(if ($name -eq 'secrets') {'ReadAndExecute'} else {'Modify'})
    }
    $secrets=Join-Path $paths.GatewayState 'secrets'
    Copy-MarbGatewaySecret $RuntimeConnectionFile (Join-Path $secrets 'runtime-connection.txt') 16384
    Copy-MarbGatewaySecret $KeyEncryptionPfx (Join-Path $secrets 'key-encryption.pfx') 1048576
    Copy-MarbGatewaySecret $KeyEncryptionPasswordFile (Join-Path $secrets 'key-encryption-password.txt') 4096
    $spec=[pscustomobject]@{schemaVersion=1;expectedServerId=$ExpectedServerId.ToString('D');gatewaySid=$journal.gatewaySid
        keyEncryptionPfxSha256=(Get-MarbSha (Join-Path $secrets 'key-encryption.pfx'));keyEscrowAcknowledged=$true}
    $candidate=Join-Path $paths.GatewayState ('runtime-'+[Guid]::NewGuid().ToString('N')+'.json')
    try {
        if (Test-Path -LiteralPath $paths.GatewayRuntime -PathType Leaf) {
            $current=Read-MarbJson $paths.GatewayRuntime 65536
            if (($current | ConvertTo-Json -Depth 8 -Compress) -cne ($spec | ConvertTo-Json -Depth 8 -Compress)) {
                throw 'Established runtime identity or encryption key differs; no implicit replacement.'
            }
        }
        Write-MarbJson $candidate $spec
        & $exe validate-gateway-runtime $candidate | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Gateway protected runtime validation failed.' }
        if (-not (Test-Path -LiteralPath $paths.GatewayRuntime -PathType Leaf)) { Write-MarbJson $paths.GatewayRuntime $spec }
        # Stage only. No migration secret, DB writes, service start or firewall edits.
        [pscustomobject]@{runtimeConfigured=$true;registration='prepared-disabled';gatewaySid=$journal.gatewaySid
            activation='requires-core-service-contract-and-actual-provider-readiness'} | ConvertTo-Json
    } finally { if (Test-Path -LiteralPath $candidate -PathType Leaf) { Remove-Item -LiteralPath $candidate } }
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
