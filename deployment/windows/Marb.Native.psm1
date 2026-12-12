#Requires -Version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1') -Force
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Assert-MarbArchivePath([string]$Path) {
    if (-not $Path -or $Path.Length -gt 180 -or $Path -notmatch '^[A-Za-z0-9_ .-]+(/[A-Za-z0-9_ .-]+)*$') {
        throw 'Invalid ZIP entry name.'
    }
    foreach ($segment in $Path.Split('/')) {
        if ($segment -in @('.','..') -or $segment.StartsWith(' ') -or $segment.EndsWith('.') -or $segment.EndsWith(' ') -or
            [IO.Path]::GetFileNameWithoutExtension($segment) -match '^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$') {
            throw 'Unsafe ZIP path segment.'
        }
    }
}
function Get-MarbArchivePlan([IO.Compression.ZipArchive]$Archive) {
    if ($Archive.Entries.Count -lt 1 -or $Archive.Entries.Count -gt 20000) { throw 'ZIP entry count outside limit.' }
    $all = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $files = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $plan = [Collections.Generic.List[object]]::new()
    [long]$total=0
    foreach ($entry in $Archive.Entries) {
        $directory = $entry.FullName.EndsWith('/')
        $name = if ($directory) { $entry.FullName.Substring(0,$entry.FullName.Length-1) } else { $entry.FullName }
        Assert-MarbArchivePath $name
        if (-not $all.Add($name)) { throw 'Duplicate or case-colliding ZIP entry.' }
        $mode = ($entry.ExternalAttributes -shr 16) -band 0xF000
        if (($entry.ExternalAttributes -band 0x400) -ne 0 -or $mode -notin @(0,0x4000,0x8000) -or
            ($directory -and $mode -eq 0x8000) -or (-not $directory -and $mode -eq 0x4000)) {
            throw 'Special file, symbolic link or reparse ZIP entry rejected.'
        }
        if ($directory) {
            if ($entry.Length -ne 0) { throw 'Invalid directory entry.' }
            continue
        }
        [void]$files.Add($name)
        if ($entry.Length -lt 0 -or $entry.Length -gt 2GB) { throw 'ZIP file too large.' }
        $total += $entry.Length
        if ($total -gt 4GB) { throw 'ZIP extracted size exceeds 4 GiB.' }
        $plan.Add([pscustomobject]@{ name=$name; entry=$entry; length=$entry.Length })
    }
    foreach ($name in $all) {
        $parent = $name
        while ($parent.Contains('/')) {
            $parent = $parent.Substring(0,$parent.LastIndexOf('/'))
            if ($files.Contains($parent)) { throw 'ZIP file/directory conflict.' }
        }
    }
    if ($plan.Count -eq 0) { throw 'ZIP has no files.' }
    $plan.ToArray()
}
function Expand-MarbCheckedArchive([string]$ArchivePath,[string]$Destination,[string[]]$RequiredExecutables) {
    Assert-MarbNoReparse $ArchivePath
    Assert-MarbNoReparse $Destination
    $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        $plan = @(Get-MarbArchivePlan $archive)
        foreach ($exe in $RequiredExecutables) {
            if (@($plan | Where-Object { [IO.Path]::GetFileName($_.name) -eq $exe }).Count -ne 1) {
                throw "Required executable absent or ambiguous: $exe"
            }
        }
        foreach ($item in $plan) {
            $path = Join-Path $Destination $item.name
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
            Assert-MarbNoReparse $path
            $source=$item.entry.Open()
            try {
                $target=[IO.FileStream]::new($path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
                try {
                    $buffer=New-Object byte[] 65536
                    [long]$count=0
                    while (($n=$source.Read($buffer,0,$buffer.Length)) -gt 0) {
                        $count += $n
                        if ($count -gt $item.length) { throw 'ZIP entry exceeded declared size.' }
                        $target.Write($buffer,0,$n)
                    }
                    if ($count -ne $item.length) { throw 'ZIP length mismatch.' }
                    $target.Flush($true)
                } finally { $target.Dispose() }
            } finally { $source.Dispose() }
            [pscustomobject]@{ path=$item.name; length=$item.length; sha256=(Get-MarbSha $path) }
        }
    } finally { $archive.Dispose() }
}
function Assert-MarbAuthenticode([string]$Path,[string]$SignerCertificateSha256) {
    Assert-MarbHash $SignerCertificateSha256
    $sig=Get-AuthenticodeSignature -LiteralPath $Path
    if ($sig.Status -ne 'Valid' -or $null -eq $sig.SignerCertificate) { throw 'Valid Authenticode signature required.' }
    $sha=[Security.Cryptography.SHA256]::Create()
    try { $digest=[BitConverter]::ToString($sha.ComputeHash($sig.SignerCertificate.RawData)).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose() }
    if ($digest -ne $SignerCertificateSha256) { throw 'Unexpected Authenticode signer certificate.' }
}
Export-ModuleMember -Function Assert-MarbArchivePath,Get-MarbArchivePlan,Expand-MarbCheckedArchive,Assert-MarbAuthenticode
