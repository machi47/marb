#Requires -Version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1')
Import-Module (Join-Path $PSScriptRoot 'Marb.Native.psm1')

# Lane12 emits an unsigned framework-dependent ZIP and a separate complete
# package-manifest.json. Translate exact independently approved bytes to the
# existing installer bundle format, without running the archive or claiming
# that reproducibility alone establishes Windows service qualification.
function Convert-MarbGatewayDevelopmentEvidence([string]$EvidenceManifest,[string]$EvidenceSha256,
    [string]$GatewayArchive,[string]$ExpectedSourceCommit,[string]$Version,[string]$StagingDirectory) {
    Assert-MarbAdmin
    Assert-MarbHash $EvidenceSha256
    if ($ExpectedSourceCommit -cnotmatch '^[a-f0-9]{40}$' -or $Version -notmatch '^[0-9A-Za-z][0-9A-Za-z.-]{0,49}$') {
        throw 'Exact reviewed tested commit and installer version required.'
    }
    Assert-MarbPrivateDirectory $StagingDirectory
    if (-not (Test-Path -LiteralPath (Join-Path $StagingDirectory '.marb-owned') -PathType Leaf)) { throw 'Unowned import stage.' }
    if (@(Get-ChildItem -LiteralPath $StagingDirectory -Force | Where-Object Name -ne '.marb-owned').Count -ne 0) {
        throw 'Import requires a new empty owned staging directory.'
    }
    Assert-MarbNoReparse $EvidenceManifest
    $info=Get-Item -LiteralPath $EvidenceManifest
    if ($info.PSIsContainer -or $info.Length -le 0 -or $info.Length -gt 4194304) { throw 'Invalid package evidence size.' }
    $evidence=Join-Path $StagingDirectory 'package-manifest.json'
    Copy-MarbCheckedFile $info.FullName $evidence $EvidenceSha256 $info.Length
    $report=Read-MarbJson $evidence 4194304
    if ($report.schemaVersion -ne 1 -or $report.runnerOs -cne 'Windows' -or
        $report.state -cne 'PASS_DEVELOPMENT_PACKAGE_ONLY' -or
        $report.qualification -cne 'UNSIGNED DEVELOPMENT BUILD; not a qualified installer' -or
        $report.testedSha -cne $ExpectedSourceCommit -or
        $report.candidateSha -cnotmatch '^[a-f0-9]{40}$' -or $report.harnessSha -cnotmatch '^[a-f0-9]{40}$') {
        throw 'Evidence does not match the independently reviewed Windows development build.'
    }
    foreach ($branch in @('lane/01-core','lane/02-windows','lane/08-identity','lane/09-networking')) {
        $matches=@($report.heads | Where-Object { $_.branch -ceq $branch })
        if ($matches.Count -ne 1 -or $matches[0].sha -cnotmatch '^[a-f0-9]{40}$') {
            throw 'Required assembled gateway source lane is absent from evidence.'
        }
    }
    $rows=@($report.packages | Where-Object { $_.name -ceq 'gateway' })
    if ($rows.Count -ne 1 -or $rows[0].state -cne 'PASS') { throw 'Unique successful gateway package required.' }
    $entry=$rows[0]
    $archive=$entry.artifact
    Assert-MarbHash $archive.sha256
    if ($entry.repeatArchiveSha256 -ne $archive.sha256 -or
        $archive.name -cne 'marb-gateway-development-win32.zip' -or
        ($archive.bytes -isnot [int] -and $archive.bytes -isnot [long]) -or
        $archive.bytes -le 0 -or $archive.bytes -gt 2GB -or
        @($archive.files).Count -notin (1..4000)) { throw 'Invalid reproducible gateway archive evidence.' }
    $expected=[Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
    [long]$total=0
    foreach ($item in $archive.files) {
        $path=[string]$item.path
        Assert-MarbArchivePath $path
        if ($path -notmatch '^[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)*$' -or $path -in @('release.json','.marb-owned') -or
            $item.mode -cnotin @('0644','0755') -or ($item.bytes -isnot [int] -and $item.bytes -isnot [long]) -or
            $item.bytes -lt 0 -or $item.bytes -gt 2GB -or $expected.ContainsKey($path)) { throw 'Invalid package inventory entry.' }
        Assert-MarbHash $item.sha256
        $total+=[long]$item.bytes
        $expected.Add($path,$item)
    }
    if ($total -gt 4GB) { throw 'Oversized gateway package inventory.' }
    foreach ($required in @('Marb.Api.exe','Marb.Api.dll','Marb.Api.runtimeconfig.json','Marb.Api.deps.json',
        'Marb.Host.Shared.dll','Marb.Modules.Networking.Gateway.dll','Marb.Modules.Identity.dll','Microsoft.Extensions.Hosting.WindowsServices.dll')) {
        if (-not $expected.ContainsKey($required)) { throw 'Actual composed gateway package is incomplete.' }
    }
    $stagedArchive=Join-Path $StagingDirectory 'gateway.zip'
    Copy-MarbCheckedFile $GatewayArchive $stagedArchive $archive.sha256 $archive.bytes
    $bundle=Join-Path $StagingDirectory 'bundle'
    Initialize-MarbDirectory $bundle
    $observed=@(Expand-MarbCheckedArchive $stagedArchive $bundle @('Marb.Api.exe'))
    if ($observed.Count -ne $expected.Count) { throw 'Package inventory count differs.' }
    $files=@(foreach ($item in ($observed | Sort-Object path)) {
        if (-not $expected.ContainsKey($item.path)) { throw 'Unexpected archived payload.' }
        $row=$expected[$item.path]
        if ($item.path -cne $row.path -or $item.length -ne $row.bytes -or $item.sha256 -ne $row.sha256) {
            throw 'Archived file differs from approved inventory.'
        }
        @{path=$item.path;length=$item.length;sha256=$item.sha256}
    })
    $manifest=Join-Path $bundle 'release.json'
    Write-MarbJson $manifest @{schemaVersion=1;dataSchema=1;runtime='win-x64';version=$Version
        bundleKind='gateway';gatewayConfigSchema=1;windowsServiceContract=1;sourceCommit=$report.testedSha
        entryPoint='Marb.Api.exe';files=$files
        developmentEvidence=@{sha256=$EvidenceSha256.ToLowerInvariant();archiveSha256=$archive.sha256
            candidateSha=$report.candidateSha;harnessSha=$report.harnessSha;qualification='unsigned-development-only'}}
    $digest=Get-MarbSha $manifest
    [void](Get-MarbManifest $bundle $digest Gateway)
    [pscustomobject]@{packageDirectory=$bundle;manifestSha256=$digest;sourceCommit=$report.testedSha
        qualification='unsigned-development-only';archiveVerified=$true;activated=$false}
}
Export-ModuleMember -Function Convert-MarbGatewayDevelopmentEvidence
