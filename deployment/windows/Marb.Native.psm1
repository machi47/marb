#Requires -Version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1')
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
# This consumes only a protected, previously staged exact archive. It does
# not discover or execute arbitrary packages from PATH/Downloads.
function Get-MarbStagedPackage([string]$SlotName,[string]$Id,[string]$Version,[string]$Format) {
    if ($SlotName -notmatch ('^'+[Regex]::Escape($Id)+'-'+[Regex]::Escape($Version)+'-[a-f0-9]{32}$')) {
        throw 'Invalid native artifact slot.'
    }
    $paths=Get-MarbPaths
    Assert-MarbPrivateDirectory $paths.Program
    $root=Join-Path $paths.Program 'native'
    Assert-MarbPrivateDirectory $root
    $slot=Join-Path $root $SlotName
    Assert-MarbPrivateDirectory $slot
    $receipt=Read-MarbJson (Join-Path $slot 'receipt.json') 8388608
    if ($receipt.schemaVersion -ne 1 -or $receipt.id -ne $Id -or $receipt.version -ne $Version -or
        $receipt.format -ne $Format -or $receipt.state -ne 'verified-bytes-not-activated') {
        throw 'Unexpected artifact receipt.'
    }
    Assert-MarbHash $receipt.packageSha256
    $archive=Join-Path $slot ('artifact.'+$Format)
    Assert-MarbNoReparse $archive
    if ((Get-Item -LiteralPath $archive).Length -ne $receipt.packageLength -or
        (Get-MarbSha $archive) -ne $receipt.packageSha256) { throw 'Staged package changed.' }
    if ($Format -eq 'msi') { Assert-MarbAuthenticode $archive $receipt.signerCertificateSha256 }
    [pscustomobject]@{path=$archive;slot=$slot;receipt=$receipt}
}
function Get-MarbMsiIdentity([string]$Path) {
    # Read-only MSI database. Do not use Win32_Product (which can initiate repairs).
    $installer=New-Object -ComObject WindowsInstaller.Installer
    $database=$null
    $properties=[ordered]@{}
    try {
        $database=$installer.GetType().InvokeMember('OpenDatabase','InvokeMethod',$null,$installer,@($Path,0))
        $tick=[char]96
        foreach ($property in @('ProductName','ProductVersion','ProductCode','Manufacturer')) {
            $query="SELECT $tick"+"Value$tick FROM $tick"+"Property$tick WHERE $tick"+"Property$tick='$property'"
            $view=$null; $record=$null
            try {
                $view=$database.GetType().InvokeMember('OpenView','InvokeMethod',$null,$database,@($query))
                [void]$view.GetType().InvokeMember('Execute','InvokeMethod',$null,$view,$null)
                $record=$view.GetType().InvokeMember('Fetch','InvokeMethod',$null,$view,$null)
                if ($null -eq $record) { throw "MSI property missing: $property" }
                $properties[$property]=[string]$record.GetType().InvokeMember('StringData','GetProperty',$null,$record,@(1))
            } finally {
                if ($null -ne $record) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($record) }
                if ($null -ne $view) {
                    [void]$view.GetType().InvokeMember('Close','InvokeMethod',$null,$view,$null)
                    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($view)
                }
            }
        }
        [pscustomobject]$properties
    } finally {
        if ($null -ne $database) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($database) }
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer)
    }
}
function Assert-MarbTailscaleMsiIdentity($Identity,[string]$Version) {
    $product=[Guid]::Empty
    if ($Identity.ProductName -ne 'Tailscale' -or $Identity.ProductVersion -ne $Version -or
        -not [Guid]::TryParseExact([string]$Identity.ProductCode,'B',[ref]$product) -or $product -eq [Guid]::Empty -or
        [string]::IsNullOrWhiteSpace($Identity.Manufacturer)) { throw 'Unexpected Tailscale MSI product identity.' }
    $product.ToString('B').ToUpperInvariant()
}
Export-ModuleMember -Function Assert-MarbArchivePath,Get-MarbArchivePlan,Expand-MarbCheckedArchive,Assert-MarbAuthenticode,Get-MarbStagedPackage,Get-MarbMsiIdentity,Assert-MarbTailscaleMsiIdentity
