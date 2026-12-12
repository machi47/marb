#Requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory)][string]$PrimaryRoot,[Parameter(Mandatory)][string]$BackupRoot)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1') -Force
Assert-MarbAdmin
function Resolve-DirectDisk([string]$Path) {
    if ($Path -notmatch '^[A-Za-z]:\\[^:]+$' -or -not [IO.Path]::IsPathRooted($Path)) { throw 'Dedicated drive-letter directory required.' }
    Assert-MarbNoReparse $Path
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { throw 'Disk attestation root not found.' }
    $drive=[IO.DriveInfo]::new([IO.Path]::GetPathRoot($Path))
    if (-not $drive.IsReady -or $drive.DriveType -ne 'Fixed' -or $drive.DriveFormat -ne 'NTFS') { throw 'Local fixed NTFS required.' }
    $letter=$drive.Name.Substring(0,1)
    $parts=@(Get-Partition -DriveLetter $letter -ErrorAction Stop)
    if ($parts.Count -ne 1) { throw 'Ambiguous volume to partition mapping.' }
    $disks=@(Get-Disk -Number $parts[0].DiskNumber -ErrorAction Stop)
    if ($disks.Count -ne 1) { throw 'Ambiguous partition to disk mapping.' }
    $disk=$disks[0]
    if ($disk.BusType -notin @('ATA','SATA','SAS','NVMe') -or -not $disk.UniqueId -or
        $disk.IsOffline -or $disk.IsReadOnly -or $disk.HealthStatus -ne 'Healthy') {
        throw 'Virtual, removable, composite, unknown or unhealthy disk is not attested.'
    }
    [pscustomobject]@{ number=$disk.Number; uniqueId=$disk.UniqueId; bus=[string]$disk.BusType
        freeBytes=$drive.AvailableFreeSpace; capacityBytes=$drive.TotalSize }
}
try {
    $p=Resolve-DirectDisk $PrimaryRoot
    $b=Resolve-DirectDisk $BackupRoot
    $different=$p.number -ne $b.number -and $p.uniqueId -ne $b.uniqueId
    [pscustomobject]@{ schemaVersion=1; independent=$different; reason=$(if ($different) {'distinct_direct_os_disks'} else {'same_disk_or_id'})
        primary=@{bus=$p.bus;freeBytes=$p.freeBytes;capacityBytes=$p.capacityBytes}
        backup=@{bus=$b.bus;freeBytes=$b.freeBytes;capacityBytes=$b.capacityBytes} } | ConvertTo-Json -Depth 5
    if (-not $different) { exit 2 }
} catch {
    [pscustomobject]@{ schemaVersion=1; independent=$false; reason='disk_mapping_unproven' } | ConvertTo-Json
    exit 2
}
