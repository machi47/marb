#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('restic','jellyfin','ffmpeg','tailscale')][string]$Id,
    [Parameter(Mandatory)][string]$ArtifactPath,
    [Parameter(Mandatory)][string]$ExpectedSha256,
    [string]$ApprovedProvenance,
    [string]$SignerCertificateSha256
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'Marb.Native.psm1') -Force
Assert-MarbAdmin
Assert-MarbHash $ExpectedSha256
$pins=Read-MarbJson (Join-Path $PSScriptRoot 'native-pins.json') 65536
$matches=@($pins.artifacts | Where-Object id -eq $Id)
if ($pins.schemaVersion -ne 1 -or $pins.architecture -ne 'win-x64' -or $matches.Count -ne 1) { throw 'Invalid native pin catalog.' }
$pin=$matches[0]
if ($pin.sha256 -and $ExpectedSha256 -ne $pin.sha256) { throw 'Digest differs from pinned upstream release metadata.' }
if (-not $pin.sha256 -and (-not $ApprovedProvenance -or $ApprovedProvenance -notmatch '^https://[^ ]+$' -or $ApprovedProvenance.Length -gt 2048)) {
    throw 'An independently approved exact Windows package checksum and HTTPS provenance are required.'
}
if ($pin.format -eq 'msi') { Assert-MarbHash $SignerCertificateSha256 }
Assert-MarbNoReparse $ArtifactPath
$file=Get-Item -LiteralPath $ArtifactPath
if ($file.PSIsContainer -or $file.Length -le 0 -or $file.Length -gt 2GB -or
    $file.Extension -ne ('.'+$pin.format) -or ($null -ne $pin.size -and $file.Length -ne $pin.size)) { throw 'Unexpected package type or size.' }
$paths=Get-MarbPaths
$mutex=[Threading.Mutex]::new($false,'Global\MarbInstall.v1')
$locked=$false
try {
    try { $locked=$mutex.WaitOne([TimeSpan]::FromSeconds(10)) } catch [Threading.AbandonedMutexException] { $locked=$true }
    if (-not $locked) { throw 'Another lifecycle operation is active.' }
    Assert-MarbPrivateDirectory $paths.Program
    Assert-MarbPrivateDirectory $paths.State
    $root=Join-Path $paths.Program 'native'
    Initialize-MarbDirectory $root
    $slot=Join-Path $root ($Id+'-'+$pin.version+'-'+[Guid]::NewGuid().ToString('N'))
    Initialize-MarbDirectory $slot
    $package=Join-Path $slot ('artifact.'+$pin.format)
    # Copy to private destination and verify the trusted digest before parsing or inspecting.
    Copy-MarbCheckedFile $file.FullName $package $ExpectedSha256 $file.Length
    $inventory=@()
    if ($pin.format -eq 'zip') {
        $payload=Join-Path $slot 'payload'
        [void][IO.Directory]::CreateDirectory($payload)
        $inventory=@(Expand-MarbCheckedArchive $package $payload @($pin.requiredExecutables))
    } else {
        Assert-MarbAuthenticode $package $SignerCertificateSha256
    }
    $receipt=[ordered]@{ schemaVersion=1; id=$Id; version=$pin.version; source=$pin.source
        packageSha256=$ExpectedSha256.ToLowerInvariant(); packageLength=$file.Length; format=$pin.format
        approvedProvenance=$ApprovedProvenance; signerCertificateSha256=$SignerCertificateSha256
        license=$pin.license; files=$inventory; state='verified-bytes-not-activated' }
    Write-MarbJson (Join-Path $slot 'receipt.json') $receipt
    [pscustomobject]@{ path=$slot; state=$receipt.state; id=$Id; version=$pin.version; packageSha256=$receipt.packageSha256 } | ConvertTo-Json -Depth 5
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
