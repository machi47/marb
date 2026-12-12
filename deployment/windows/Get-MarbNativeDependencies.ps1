#Requires -Version 5.1
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'Marb.Native.psm1') -Force
Assert-MarbAdmin
$paths=Get-MarbPaths
Assert-MarbPrivateDirectory $paths.Program
$root=Join-Path $paths.Program 'native'
$pins=Read-MarbJson (Join-Path $PSScriptRoot 'native-pins.json') 65536
$report=[Collections.Generic.List[object]]::new()
foreach ($pin in $pins.artifacts) {
    $report.Add([pscustomobject]@{ id=$pin.id; version=$pin.version; state='not-staged'; source=$pin.source })
}
if (Test-Path -LiteralPath $root -PathType Container) {
    Assert-MarbPrivateDirectory $root
    foreach ($slot in Get-ChildItem -LiteralPath $root -Directory -Force) {
        try {
            Assert-MarbPrivateDirectory $slot.FullName
            $r=Read-MarbJson (Join-Path $slot.FullName 'receipt.json') 8388608
            $pin=@($pins.artifacts | Where-Object id -eq $r.id)
            if ($pin.Count -ne 1 -or $r.schemaVersion -ne 1 -or $r.version -ne $pin[0].version -or $r.format -ne $pin[0].format -or
                $r.state -ne 'verified-bytes-not-activated' -or ($pin[0].sha256 -and $r.packageSha256 -ne $pin[0].sha256)) {
                throw 'Unexpected receipt.'
            }
            Assert-MarbHash $r.packageSha256
            $archive=Join-Path $slot.FullName ('artifact.'+$r.format)
            Assert-MarbNoReparse $archive
            if ((Get-Item -LiteralPath $archive).Length -ne $r.packageLength -or (Get-MarbSha $archive) -ne $r.packageSha256) { throw 'Artifact changed.' }
            $expected=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            $executables=[Collections.Generic.List[object]]::new()
            if ($r.format -eq 'zip') {
                if (@($r.files).Count -notin (1..20000)) { throw 'Invalid file inventory.' }
                $payload=Join-Path $slot.FullName 'payload'
                Assert-MarbNoReparse $payload
                foreach ($f in $r.files) {
                    Assert-MarbArchivePath $f.path
                    Assert-MarbHash $f.sha256
                    $path=Join-Path $payload $f.path
                    Assert-MarbNoReparse $path
                    if (-not $expected.Add($path) -or (Get-Item -LiteralPath $path).Length -ne $f.length -or (Get-MarbSha $path) -ne $f.sha256) { throw 'Payload changed.' }
                    if ([IO.Path]::GetFileName($path) -in @($pin[0].requiredExecutables)) {
                        $executables.Add([pscustomobject]@{ path=$path; sha256=$f.sha256 })
                    }
                }
                foreach ($item in Get-ChildItem -LiteralPath $payload -Recurse -Force) {
                    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected payload reparse point.' }
                    if (-not $item.PSIsContainer -and -not $expected.Remove($item.FullName)) { throw 'Unexpected payload file.' }
                }
                if ($expected.Count -ne 0 -or $executables.Count -ne @($pin[0].requiredExecutables).Count) { throw 'Incomplete payload.' }
            } else {
                Assert-MarbAuthenticode $archive $r.signerCertificateSha256
            }
            $report.Add([pscustomobject]@{ id=$r.id; version=$r.version; state='verified-bytes-not-activated'; slot=$slot.Name
                packageSha256=$r.packageSha256; executables=$executables.ToArray() })
        } catch {
            $report.Add([pscustomobject]@{ slot=$slot.Name; state='unavailable'; reason='artifact_or_receipt_invalid' })
        }
    }
}
[pscustomobject]@{ artifacts=$report.ToArray(); serviceActivation='separate'; productionQualified=$false } | ConvertTo-Json -Depth 8
