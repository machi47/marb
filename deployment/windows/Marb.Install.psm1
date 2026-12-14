# Windows PowerShell 5.1, x64, elevated. Never import modules from the payload.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$script:SystemSid = [System.Security.Principal.SecurityIdentifier]::new('S-1-5-18')
$script:AdminsSid = [System.Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')

function Assert-MarbAdmin {
    if (-not [Environment]::Is64BitProcess -or [Environment]::OSVersion.Platform -ne 'Win32NT') {
        throw 'Run in native x64 Windows PowerShell.'
    }
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Explicit elevation required. Open Windows PowerShell as administrator; no automatic elevation.'
    }
}
function Get-MarbPaths {
    $state = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Marb'
    $program = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Marb'
    [pscustomobject]@{ State=$state; Program=$program; Slots=(Join-Path $program 'slots')
        Journal=(Join-Path $state 'install.json'); Config=(Join-Path $state 'host.json')
        ConfigPending=(Join-Path $state 'host-config-pending.json')
        WslControl=(Join-Path $state 'wsl-control'); WslStatus=(Join-Path $state 'wsl-status')
        WslBinding=(Join-Path $state 'wsl-binding.json')
        GatewaySlots=(Join-Path $program 'gateway-slots'); GatewayState=(Join-Path $state 'gateway')
        GatewayJournal=(Join-Path $state 'gateway-install.json'); GatewayRuntime=(Join-Path $state 'gateway\runtime.json') }
}
function Assert-MarbNoReparse([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    while ($full) {
        if (Test-Path -LiteralPath $full) {
            if ((Get-Item -LiteralPath $full -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Reparse point not allowed: $full"
            }
        }
        $parent = [IO.Path]::GetDirectoryName($full)
        if (-not $parent -or $parent -eq $full) { break }
        $full = $parent
    }
}
function New-MarbAcl {
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetOwner($script:AdminsSid)
    $acl.SetAccessRuleProtection($true,$false)
    foreach ($sid in @($script:SystemSid,$script:AdminsSid)) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl',
            'ContainerInherit,ObjectInherit','None','Allow'))
    }
    $acl
}
# Use the in-process .NET Framework ACL APIs in native Windows PowerShell.
# This avoids depending on Microsoft.PowerShell.Security module autoload.
function Get-MarbDirectoryAcl([string]$Path) {
    Assert-MarbNoReparse $Path
    $directory=[IO.DirectoryInfo]::new($Path)
    if (-not $directory.Exists) { throw "Directory missing: $Path" }
    $sections=[Security.AccessControl.AccessControlSections]::Access -bor
        [Security.AccessControl.AccessControlSections]::Owner -bor
        [Security.AccessControl.AccessControlSections]::Group
    $directory.GetAccessControl($sections)
}
function Set-MarbDirectoryAcl([string]$Path,[Security.AccessControl.DirectorySecurity]$Acl) {
    Assert-MarbNoReparse $Path
    $directory=[IO.DirectoryInfo]::new($Path)
    if (-not $directory.Exists) { throw "Directory missing: $Path" }
    $directory.SetAccessControl($Acl)
}
# Service SID derived by SCM itself, independent of whether the registration
# still exists. Only this fixed service may receive parent traversal metadata.
function Get-MarbGatewaySid {
    $sc=Join-Path $env:SystemRoot 'System32\sc.exe'
    $output=@(& $sc showsid MarbGateway)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve fixed MarbGateway service SID.' }
    $matches=[Regex]::Matches(($output -join ' '),'S-1-5-80-(?:\d+-){4}\d+')
    if ($matches.Count -ne 1) { throw 'Ambiguous fixed service SID.' }
    [Security.Principal.SecurityIdentifier]::new($matches[0].Value)
}
function Test-MarbGatewayTraversalRule([string]$Path,$Rule) {
    $paths=Get-MarbPaths
    $full=[IO.Path]::GetFullPath($Path).TrimEnd('\')
    if ($full -notin @($paths.State,$paths.Program,$paths.GatewaySlots) -or
        $Rule.IsInherited -or $Rule.InheritanceFlags -ne [Security.AccessControl.InheritanceFlags]::None -or
        $Rule.PropagationFlags -ne [Security.AccessControl.PropagationFlags]::None) { return $false }
    $allowed=[int]([Security.AccessControl.FileSystemRights]::ReadAttributes -bor
        [Security.AccessControl.FileSystemRights]::Traverse -bor [Security.AccessControl.FileSystemRights]::Synchronize)
    if (([int]$Rule.FileSystemRights -band (-bnot $allowed)) -ne 0) { return $false }
    $Rule.IdentityReference.Value -eq (Get-MarbGatewaySid).Value
}
function Grant-MarbGatewayTraversal([string]$Path) {
    Assert-MarbPrivateDirectory $Path
    $paths=Get-MarbPaths
    if ([IO.Path]::GetFullPath($Path).TrimEnd('\') -notin @($paths.State,$paths.Program,$paths.GatewaySlots)) {
        throw 'Traversal may only be delegated on the fixed host/gateway ancestors.'
    }
    $acl=Get-MarbDirectoryAcl $Path
    $rights=[Security.AccessControl.FileSystemRights]::ReadAttributes -bor [Security.AccessControl.FileSystemRights]::Traverse
    $acl.SetAccessRule([Security.AccessControl.FileSystemAccessRule]::new((Get-MarbGatewaySid),$rights,
        [Security.AccessControl.InheritanceFlags]::None,[Security.AccessControl.PropagationFlags]::None,
        [Security.AccessControl.AccessControlType]::Allow))
    Set-MarbDirectoryAcl $Path $acl
    Assert-MarbPrivateDirectory $Path
}
function Assert-MarbPrivateDirectory([string]$Path) {
    Assert-MarbNoReparse $Path
    $item = Get-Item -LiteralPath $Path -Force
    if (-not $item.PSIsContainer) { throw "Not a directory: $Path" }
    $acl = Get-MarbDirectoryAcl $Path
    if (-not $acl.AreAccessRulesProtected) { throw "Unexpected inherited ACL: $Path" }
    if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin @($script:SystemSid.Value,$script:AdminsSid.Value)) {
        throw "Unexpected owner: $Path"
    }
    foreach ($rule in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin @($script:SystemSid.Value,$script:AdminsSid.Value)) {
            if (-not (Test-MarbGatewayTraversalRule $Path $rule)) { throw "Unexpected access grant: $Path" }
        }
    }
}
function Initialize-MarbDirectory([string]$Path,[string]$Marker = '.marb-owned') {
    Assert-MarbNoReparse $Path
    if (Test-Path -LiteralPath $Path) {
        Assert-MarbPrivateDirectory $Path
        if (-not (Test-Path -LiteralPath (Join-Path $Path $Marker) -PathType Leaf)) {
            throw "Will not adopt an existing unmarked directory: $Path"
        }
        return
    }
    if (-not (Test-Path -LiteralPath ([IO.Path]::GetDirectoryName($Path)) -PathType Container)) {
        throw "Parent must already exist: $Path"
    }
    [void][IO.Directory]::CreateDirectory($Path,(New-MarbAcl))
    Assert-MarbPrivateDirectory $Path
    [IO.File]::WriteAllText((Join-Path $Path $Marker),"Marb v1")
}
function Assert-MarbDataRoot([string]$Path,[switch]$SkipMinimum) {
    if (-not $Path -or $Path -notmatch '^[A-Za-z]:\\[A-Za-z0-9][A-Za-z0-9_. -]{0,63}$' -or
        $Path.EndsWith('.') -or $Path.EndsWith(' ')) {
        throw 'Select one dedicated top-level directory on a local fixed NTFS volume, e.g. D:\MarbData.'
    }
    if ([IO.Path]::GetFileNameWithoutExtension($Path) -match '^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$') {
        throw 'Reserved Windows filename.'
    }
    Assert-MarbNoReparse $Path
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Path))
    if (-not $drive.IsReady -or $drive.DriveType -ne 'Fixed' -or $drive.DriveFormat -ne 'NTFS') {
        throw 'Data volume must be ready, fixed, local NTFS.'
    }
    if (-not $SkipMinimum -and $drive.AvailableFreeSpace -lt 10GB) { throw 'At least 10 GiB of free capacity is required for install.' }
    $drive
}
function Write-MarbJson([string]$Path,$Value) {
    $temp = "$Path.$([Guid]::NewGuid().ToString('N')).tmp"
    $encoding = [Text.UTF8Encoding]::new($false)
    try {
        $bytes = $encoding.GetBytes(($Value | ConvertTo-Json -Depth 20 -Compress))
        $stream = [IO.FileStream]::new($temp,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None,[int]4096,[IO.FileOptions]::WriteThrough)
        try { $stream.Write($bytes,0,$bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
        if ([IO.File]::Exists($Path)) { [IO.File]::Replace($temp,$Path,[NullString]::Value) }
        else { [IO.File]::Move($temp,$Path) }
    } finally { if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) } }
}
function Read-MarbJson([string]$Path,[long]$MaxBytes = 1048576) {
    Assert-MarbNoReparse $Path
    if ((Get-Item -LiteralPath $Path).Length -gt $MaxBytes) { throw 'JSON input exceeds size bound.' }
    Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json
}
function Get-MarbPreflight {
    $os = Get-CimInstance Win32_OperatingSystem -OperationTimeoutSec 15
    $volumes = @([IO.DriveInfo]::GetDrives() | Where-Object { $_.IsReady -and $_.DriveType -eq 'Fixed' -and $_.DriveFormat -eq 'NTFS' } |
        ForEach-Object { [pscustomobject]@{ root=$_.RootDirectory.FullName; freeBytes=$_.AvailableFreeSpace; totalBytes=$_.TotalSize } })
    $features = @('Microsoft-Windows-Subsystem-Linux','VirtualMachinePlatform' | ForEach-Object {
        $f = Get-WindowsOptionalFeature -Online -FeatureName $_
        [pscustomobject]@{ name=$_; state=[string]$f.State }
    })
    [pscustomobject]@{ supportedWindows=([int]$os.BuildNumber -ge 22000 -and $os.ProductType -eq 1)
        build=$os.BuildNumber; x64=([Environment]::Is64BitOperatingSystem -and $env:PROCESSOR_ARCHITECTURE -eq 'AMD64')
        volumes=$volumes; wslFeatures=$features; wslExecutable=[IO.File]::Exists((Join-Path $env:SystemRoot 'System32\wsl.exe'))
        pendingReboot=((Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') -or
                       (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired'))
    }
}
function Get-MarbSha([string]$Path) {
    $stream=[IO.FileStream]::new($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    $hash=[Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-','').ToLowerInvariant() }
    finally { $hash.Dispose(); $stream.Dispose() }
}
function Assert-MarbHash([string]$Expected) {
    if ($Expected -notmatch '^[a-fA-F0-9]{64}$') { throw 'A trusted SHA-256 is required.' }
}
function Get-MarbManifest([string]$Directory,[string]$Expected,[ValidateSet('Host','Gateway')][string]$Kind='Host') {
    Assert-MarbHash $Expected
    $manifestPath = Join-Path $Directory 'release.json'
    Assert-MarbNoReparse $manifestPath
    $info = Get-Item -LiteralPath $manifestPath
    if ($info.Length -gt 1048576) { throw 'Oversized release manifest.' }
    $bytes = [IO.File]::ReadAllBytes($manifestPath)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $actual = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose() }
    if ($actual -ne $Expected) { throw 'Release manifest digest mismatch.' }
    $m = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
    if ($m.schemaVersion -ne 1 -or $m.dataSchema -ne 1 -or $m.runtime -ne 'win-x64' -or
        $m.version -notmatch '^[0-9A-Za-z][0-9A-Za-z.-]{0,49}$' -or @($m.files).Count -notin (1..4000)) {
        throw 'Unsupported manifest or schema; no implicit data migration.'
    }
    if ($Kind -eq 'Host') {
        if ($m.hostConfigSchema -ne 1) { throw 'Unsupported host configuration schema.' }
        $required=@('Marb.Host.Windows.exe','Marb.Wsl.Worker.ps1')
    } else {
        if ($m.bundleKind -ne 'gateway' -or $m.gatewayConfigSchema -ne 1 -or $m.windowsServiceContract -ne 1 -or
            $m.sourceCommit -notmatch '^[a-f0-9]{40}$' -or $m.entryPoint -ne 'Marb.Api.exe') {
            throw 'A reviewed canonical gateway package and Windows service contract v1 are required.'
        }
        $required=@('Marb.Api.exe','Marb.Api.dll','Marb.Api.runtimeconfig.json','Marb.Api.deps.json')
    }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    [long]$total = 0
    foreach ($file in $m.files) {
        $path = [string]$file.path
        if ($path.Length -gt 180 -or $path -notmatch '^[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)*$' -or
            $path -eq 'release.json' -or -not $seen.Add($path)) { throw 'Invalid or duplicate artifact path.' }
        foreach ($segment in $path.Split('/')) {
            if ($segment -in @('.','..') -or $segment.EndsWith('.') -or
                [IO.Path]::GetFileNameWithoutExtension($segment) -match '^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$') {
                throw 'Unsafe artifact path.'
            }
        }
        Assert-MarbHash $file.sha256
        if ($file.length -lt 0 -or $file.length -gt 2GB) { throw 'Invalid artifact size.' }
        $total += [long]$file.length
    }
    if ($total -gt 4GB -or @($required | Where-Object { -not $seen.Contains($_) }).Count -ne 0) {
        throw 'Incomplete or oversized bundle.'
    }
    $m
}
function Copy-MarbCheckedFile([string]$Source,[string]$Destination,[string]$Hash,[long]$Length) {
    Assert-MarbNoReparse $Source
    Assert-MarbNoReparse $Destination
    $inputStream = [IO.FileStream]::new($Source,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        if ($inputStream.Length -ne $Length) { throw 'Artifact length mismatch.' }
        $outputStream = [IO.FileStream]::new($Destination,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try { $inputStream.CopyTo($outputStream); $outputStream.Flush($true) } finally { $outputStream.Dispose() }
    } finally { $inputStream.Dispose() }
    if ((Get-MarbSha $Destination) -ne $Hash) { throw 'Copied artifact digest mismatch.' }
}
function New-MarbSlot([string]$PackageDirectory,[string]$ManifestSha256,[ValidateSet('Host','Gateway')][string]$Kind='Host') {
    $paths = Get-MarbPaths
    $manifest = Get-MarbManifest $PackageDirectory $ManifestSha256 $Kind
    $name = "$($manifest.version)-$([Guid]::NewGuid().ToString('N'))"
    $root=if ($Kind -eq 'Gateway') { $paths.GatewaySlots } else { $paths.Slots }
    $destination = Join-Path $root $name
    Initialize-MarbDirectory $destination
    # Incomplete slots remain inert and are never activated. No recursive cleanup of data.
    foreach ($file in $manifest.files) {
        $src = Join-Path $PackageDirectory $file.path
        $dst = Join-Path $destination $file.path
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dst))
        Copy-MarbCheckedFile $src $dst $file.sha256 $file.length
    }
    $srcManifest = Join-Path $PackageDirectory 'release.json'
    Copy-MarbCheckedFile $srcManifest (Join-Path $destination 'release.json') $ManifestSha256 (Get-Item -LiteralPath $srcManifest).Length
    [pscustomobject]@{ slot=$name; version=$manifest.version; manifestSha256=$ManifestSha256.ToLowerInvariant() }
}
function Get-MarbSlotPath($Slot,[ValidateSet('Host','Gateway')][string]$Kind='Host') {
    if ($null -eq $Slot -or $Slot.slot -notmatch '^[0-9A-Za-z][0-9A-Za-z.-]{0,49}-[a-f0-9]{32}$') { throw 'Invalid slot identity.' }
    $paths=Get-MarbPaths
    $root=if ($Kind -eq 'Gateway') { $paths.GatewaySlots } else { $paths.Slots }
    $path = Join-Path $root $Slot.slot
    Assert-MarbNoReparse $path
    $path
}
function Test-MarbSlot($Slot,[ValidateSet('Host','Gateway')][string]$Kind='Host') {
    $dir = Get-MarbSlotPath $Slot $Kind
    $m = Get-MarbManifest $dir $Slot.manifestSha256 $Kind
    if ($m.version -ne $Slot.version) { throw 'Slot version mismatch.' }
    foreach ($file in $m.files) {
        $path = Join-Path $dir $file.path
        Assert-MarbNoReparse $path
        if ((Get-Item -LiteralPath $path).Length -ne $file.length -or (Get-MarbSha $path) -ne $file.sha256) {
            throw "Slot payload failed integrity check: $($file.path)"
        }
    }
    # A DLL not listed in the manifest could otherwise be loaded by a trusted executable.
    $expected = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $m.files) { [void]$expected.Add(([string]$file.path).Replace('/','\')) }
    [void]$expected.Add('release.json'); [void]$expected.Add('.marb-owned')
    foreach ($item in Get-ChildItem -LiteralPath $dir -Recurse -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected reparse point in slot.' }
        if (-not $item.PSIsContainer -and -not $expected.Remove($item.FullName.Substring($dir.Length+1))) {
            throw 'Unexpected file in slot.'
        }
    }
    if ($expected.Count -ne 0) { throw 'Missing slot files.' }
    $exe=if ($Kind -eq 'Gateway') { 'Marb.Api.exe' } else { 'Marb.Host.Windows.exe' }
    Join-Path $dir $exe
}
function Get-MarbService {
    Get-CimInstance Win32_Service -Filter "Name='MarbHost'" -OperationTimeoutSec 15
}
function Get-MarbImagePath($Slot) { '"' + (Join-Path (Get-MarbSlotPath $Slot) 'Marb.Host.Windows.exe') + '"' }
function Assert-MarbServiceOwned($Service,$Slots) {
    if ($null -eq $Service) { return }
    if ($Service.StartName -notin @('LocalSystem','NT AUTHORITY\SYSTEM')) { throw 'Unexpected service identity.' }
    $allowed = @($Slots | Where-Object { $null -ne $_ } | ForEach-Object { Get-MarbImagePath $_ })
    if ($Service.PathName -notin $allowed) { throw 'Existing MarbHost service does not match the installer journal.' }
}
function Stop-MarbService {
    $service = Get-Service -Name MarbHost -ErrorAction Stop
    try {
        if ($service.Status -ne 'Stopped') {
            if ($service.Status -ne 'StopPending') { $service.Stop() }
            $service.WaitForStatus([ServiceProcess.ServiceControllerStatus]::Stopped,[TimeSpan]::FromSeconds(30))
        }
    } finally { $service.Dispose() }
}
function Set-MarbService($Slot,$AllowedSlots) {
    $exe = Test-MarbSlot $Slot
    $image = '"' + $exe + '"'
    $service = Get-MarbService
    Assert-MarbServiceOwned $service $AllowedSlots
    if ($null -eq $service) {
        $created=New-Service -Name MarbHost -BinaryPathName $image -DisplayName 'Marb Host Supervisor' -StartupType Automatic
        $created.Dispose()
    } else {
        Stop-MarbService
        $result = Invoke-CimMethod -InputObject $service -MethodName Change -Arguments @{ PathName=$image; StartMode='Automatic' } -OperationTimeoutSec 15
        if ($result.ReturnValue -ne 0) { throw "SCM configuration failed ($($result.ReturnValue))." }
    }
    if (-not [Diagnostics.EventLog]::SourceExists('MarbHost')) {
        New-EventLog -LogName Application -Source MarbHost
    } elseif ([Diagnostics.EventLog]::LogNameFromSourceName('MarbHost','.') -ne 'Application') {
        throw 'Existing event source is not the expected application log.'
    }
    $sc = Join-Path $env:SystemRoot 'System32\sc.exe'
    & $sc failure MarbHost reset= 86400 actions= restart/5000/restart/15000/restart/60000 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Cannot configure service recovery.' }
    & $sc failureflag MarbHost 1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Cannot configure service failure flag.' }
    Start-Service -Name MarbHost
    $controller=Get-Service -Name MarbHost
    try { $controller.WaitForStatus([ServiceProcess.ServiceControllerStatus]::Running,[TimeSpan]::FromSeconds(30)) }
    finally { $controller.Dispose() }
}
function Remove-MarbService($AllowedSlots) {
    $service = Get-MarbService
    if ($null -eq $service) { return }
    Assert-MarbServiceOwned $service $AllowedSlots
    Stop-MarbService
    & (Join-Path $env:SystemRoot 'System32\sc.exe') delete MarbHost | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Service deletion failed.' }
    # SCM delete is asynchronous when an open service handle still exists.
    $timer=[Diagnostics.Stopwatch]::StartNew()
    do {
        if ($null -eq (Get-MarbService)) { return }
        Start-Sleep -Milliseconds 250
    } while ($timer.Elapsed.TotalSeconds -lt 30)
    throw 'Service deletion has not settled; retain journal/data and retry after handles close.'
}
function Get-MarbStatus([string]$Exe) {
    $start = [Diagnostics.ProcessStartInfo]::new($Exe,'status')
    $start.UseShellExecute=$false; $start.CreateNoWindow=$true
    $start.RedirectStandardOutput=$true; $start.RedirectStandardError=$true
    $process = [Diagnostics.Process]::Start($start)
    try {
        $out = $process.StandardOutput.ReadToEndAsync()
        $err = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(12000)) { $process.Kill(); throw 'Host IPC status timed out.' }
        if (-not $out.Wait(2000) -or -not $err.Wait(2000)) { throw 'Host IPC output timeout.' }
        if ($process.ExitCode -ne 0) {
            # Host CLI only emits its exception type. Never relay arbitrary child stderr
            # into an installer log or report.
            $safe='unknown'
            if ($err.Result.Length -le 512 -and $err.Result.Trim() -cmatch '^Marb host failed: ([A-Za-z0-9_]{1,80})$') { $safe=$Matches[1] }
            throw "Host IPC status failed ($safe)."
        }
        if ($out.Result.Length -gt 65536) { throw 'Oversized host status.' }
        $reply = $out.Result | ConvertFrom-Json
        if ($reply.version -ne 1 -or -not $reply.ok -or $null -eq $reply.status) { throw 'Invalid status reply.' }
        $reply.status
    } finally { $process.Dispose() }
}
function Wait-MarbHost($Slot,[bool]$RequireReady,[ValidateRange(3,120)][int]$TimeoutSeconds=60) {
    $exe = Join-Path (Get-MarbSlotPath $Slot) 'Marb.Host.Windows.exe'
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        try {
            $status = Get-MarbStatus $exe
            if ($status.initialized -and ($status.ready -or -not $RequireReady)) { return $status }
        } catch { Write-Verbose "Host not ready: $($_.Exception.GetType().Name)" }
        Start-Sleep -Milliseconds 1000
    } while ($timer.Elapsed.TotalSeconds -lt $TimeoutSeconds)
    throw 'Host did not reach the required readiness state.'
}
function Restore-MarbPending($State) {
    if ($null -eq $State.pending) { return }
    $paths = Get-MarbPaths
    $p = $State.pending
    if ($p.oldInstalled) {
        Set-MarbService $p.oldActive @($p.oldActive,$p.candidate)
        [void](Wait-MarbHost $p.oldActive ([bool]$p.requireReady))
    } else {
        Remove-MarbService @($p.candidate)
    }
    $State.active=$p.oldActive; $State.previous=$p.oldPrevious; $State.installed=$p.oldInstalled
    $State.pending=$null
    Write-MarbJson $paths.Journal $State
}

# Shared activation transaction used by the supported Windows 11 installer
# and the isolated hosted Windows SCM qualification. Caller serializes the
# lifecycle and validates OS/data-root prerequisites before selecting a slot.
function Invoke-MarbHostSlotActivation($State,$Candidate,
    [ValidateSet('Install','Upgrade','Repair','Rollback')][string]$Action,
    [bool]$RequireReady,[bool]$PriorReady,
    [ValidateRange(3,120)][int]$ReadinessTimeoutSeconds=60) {
    Assert-MarbAdmin
    if ($null -ne $State.pending -or ($Action -eq 'Install' -and $State.installed) -or
        ($Action -ne 'Install' -and -not $State.installed)) { throw 'Activation requires a settled compatible install journal.' }
    $paths=Get-MarbPaths
    Assert-MarbPrivateDirectory $paths.State
    Assert-MarbPrivateDirectory $paths.Program
    Assert-MarbPrivateDirectory $paths.Slots
    if (Test-Path -LiteralPath $paths.ConfigPending -PathType Leaf) { throw 'Recover pending host configuration before changing slots.' }
    [void](Test-MarbSlot $Candidate)
    Assert-MarbServiceOwned (Get-MarbService) @($State.active,$State.previous)
    if ($Action -eq 'Repair' -and $Candidate.manifestSha256 -ne $State.active.manifestSha256) {
        throw 'Repair must use the exact installed manifest.'
    }
    if ($Action -eq 'Rollback' -and ($null -eq $State.previous -or $Candidate.slot -ne $State.previous.slot -or
        $Candidate.manifestSha256 -ne $State.previous.manifestSha256)) { throw 'Rollback must use the exact retained prior slot.' }
    $State.pending=[pscustomobject]@{candidate=$Candidate;oldActive=$State.active;oldPrevious=$State.previous
        oldInstalled=$State.installed;requireReady=$PriorReady}
    Write-MarbJson $paths.Journal $State
    try {
        Set-MarbService $Candidate @($State.active,$State.previous,$Candidate)
        $status=Wait-MarbHost $Candidate ($RequireReady -or $PriorReady) $ReadinessTimeoutSeconds
        if ($null -eq $State.active -or $State.active.slot -ne $Candidate.slot) {
            if ($Action -ne 'Repair') { $State.previous=$State.active }
        }
        $State.active=$Candidate; $State.installed=$true; $State.pending=$null
        Write-MarbJson $paths.Journal $State
        $status
    } catch {
        $failure=$_
        $persisted=Read-MarbJson $paths.Journal
        try { Restore-MarbPending $persisted }
        catch { Write-Warning 'Automatic rollback failed; journal and all data retained. Repair must resolve it.' }
        throw $failure
    }
}


function Test-MarbSameJson($Left,$Right) {
    ($Left | ConvertTo-Json -Depth 20 -Compress) -ceq ($Right | ConvertTo-Json -Depth 20 -Compress)
}
function Assert-MarbHostConfigForSlot($State,$Config) {
    if ($null -eq $Config -or $Config.schemaVersion -ne 1 -or $Config.dataRoot -ne $State.dataRoot) {
        throw 'Host configuration and installation identity differ.'
    }
    $paths=Get-MarbPaths
    $candidate=Join-Path $paths.State ('host-validate-'+[Guid]::NewGuid().ToString('N')+'.json')
    try {
        Write-MarbJson $candidate $Config
        $exe=Test-MarbSlot $State.active
        & $exe validate-config $candidate | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Host rejected configuration.' }
    } finally {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { Remove-Item -LiteralPath $candidate }
    }
}
function Restore-MarbHostConfigurationPending($State) {
    $paths=Get-MarbPaths
    if (-not (Test-Path -LiteralPath $paths.ConfigPending -PathType Leaf)) { return }
    if (-not $State.installed -or $null -ne $State.pending) { throw 'Restore host slot activation before configuration recovery.' }
    $pending=Read-MarbJson $paths.ConfigPending 262144
    if ($pending.schemaVersion -ne 1 -or $pending.slot -ne $State.active.slot -or
        $pending.manifestSha256 -ne $State.active.manifestSha256 -or $pending.priorReady -isnot [bool]) {
        throw 'Configuration recovery journal does not match the active host.'
    }
    Assert-MarbHostConfigForSlot $State $pending.old
    Assert-MarbHostConfigForSlot $State $pending.candidate
    if (Test-Path -LiteralPath $paths.Config -PathType Leaf) {
        $actual=Read-MarbJson $paths.Config 65536
        if (-not (Test-MarbSameJson $actual $pending.old) -and -not (Test-MarbSameJson $actual $pending.candidate)) {
            throw 'Host configuration changed outside pending transaction; retain journal for local inspection.'
        }
    }
    Write-MarbJson $paths.Config $pending.old
    Set-MarbService $State.active @($State.active)
    [void](Wait-MarbHost $State.active ([bool]$pending.priorReady))
    Remove-Item -LiteralPath $paths.ConfigPending -ErrorAction Stop
}
function Invoke-MarbHostConfigurationChange($State,$New,[bool]$RequireReady=$false,[switch]$AllowWslChange) {
    Assert-MarbAdmin
    $paths=Get-MarbPaths
    Assert-MarbPrivateDirectory $paths.State
    Assert-MarbPrivateDirectory $paths.Program
    if (-not $State.installed -or $null -ne $State.pending) { throw 'Settled installation required.' }
    if (Test-Path -LiteralPath $paths.ConfigPending -PathType Leaf) { Restore-MarbHostConfigurationPending $State }
    $old=Read-MarbJson $paths.Config 65536
    if (-not $AllowWslChange -and $New.wslEnabled -ne $old.wslEnabled) { throw 'Cannot change WSL ownership through config editing.' }
    Assert-MarbHostConfigForSlot $State $old
    Assert-MarbHostConfigForSlot $State $New
    $wasReady=$false
    try { $wasReady=[bool](Get-MarbStatus (Test-MarbSlot $State.active)).ready } catch {}
    $targetReady=$RequireReady -or ($wasReady -and -not $AllowWslChange)
    if (Test-MarbSameJson $old $New) {
        try { return (Wait-MarbHost $State.active $targetReady 3) }
        catch { Set-MarbService $State.active @($State.active); return (Wait-MarbHost $State.active $targetReady) }
    }
    $pending=[pscustomobject]@{schemaVersion=1;slot=$State.active.slot;manifestSha256=$State.active.manifestSha256
        old=$old;candidate=$New;priorReady=$wasReady}
    Write-MarbJson $paths.ConfigPending $pending
    try {
        Write-MarbJson $paths.Config $New
        Set-MarbService $State.active @($State.active)
        $status=Wait-MarbHost $State.active $targetReady
        Remove-Item -LiteralPath $paths.ConfigPending -ErrorAction Stop
        $status
    } catch {
        $failure=$_
        try { Restore-MarbHostConfigurationPending $State }
        catch { Write-Warning 'Host configuration rollback not confirmed; journal and data retained.' }
        throw $failure
    }
}

# The admin-only journal is authoritative. Never rewrite the config used by a
# registered task. Legacy worker.json is preserved for the old task until it is stopped.

# Consume the exact lane-03 validate_seed.py format 1. A separately approved
# manifest digest is the trust anchor; its self-reported archive hash alone
# cannot authorize a new import. This is not a signature or boot attestation.
function Get-MarbWslSeedManifest([string]$ManifestPath,[string]$ExpectedSha256,[string]$RootfsTar) {
    Assert-MarbHash $ExpectedSha256
    Assert-MarbNoReparse $ManifestPath
    $item=Get-Item -LiteralPath $ManifestPath -Force
    if ($item.PSIsContainer -or $item.Length -le 0 -or $item.Length -gt 262144) { throw 'Invalid WSL seed manifest size.' }
    $stream=[IO.FileStream]::new($item.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        if ($stream.Length -ne $item.Length) { throw 'WSL seed manifest changed.' }
        $bytes=New-Object byte[] ([int]$stream.Length)
        $offset=0
        while ($offset -lt $bytes.Length) {
            $count=$stream.Read($bytes,$offset,$bytes.Length-$offset)
            if ($count -le 0) { throw 'Truncated WSL seed manifest.' }
            $offset+=$count
        }
        if ($stream.ReadByte() -ne -1) { throw 'WSL seed manifest changed.' }
    } finally { $stream.Dispose() }
    $sha=[Security.Cryptography.SHA256]::Create()
    try { $digest=[BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose() }
    if ($digest -ne $ExpectedSha256) { throw 'WSL seed manifest digest mismatch.' }
    $m=[Text.UTF8Encoding]::new($false,$true).GetString($bytes) | ConvertFrom-Json
    $keys=@('format','platform','baseImage','buildImageId','rootfsSha256','rootfsBytes','packagePins','packageInventorySha256','packageCount','seedSourceSha256','qualification')
    if ($null -eq $m -or @($m.PSObject.Properties).Count -ne $keys.Count -or
        @($m.PSObject.Properties.Name | Where-Object { $_ -cnotin $keys }).Count -ne 0 -or
        $m.format -ne 1 -or $m.platform -cne 'wsl2-amd64' -or
        $m.baseImage -cnotmatch '^docker\.io/library/ubuntu@sha256:[0-9a-f]{64}$' -or
        $m.buildImageId -cnotmatch '^sha256:[0-9a-f]{64}$' -or
        ($m.rootfsBytes -isnot [int] -and $m.rootfsBytes -isnot [long]) -or
        $m.rootfsBytes -le 0 -or $m.rootfsBytes -gt 8GB -or
        ($m.packageCount -isnot [int] -and $m.packageCount -isnot [long]) -or
        $m.packageCount -lt 4 -or $m.packageCount -gt 100000 -or
        $m.qualification -cne 'archive-validated; WSL import/boot and release approval pending') {
        throw 'Unsupported or incomplete lane-03 seed manifest.'
    }
    Assert-MarbHash $m.rootfsSha256
    Assert-MarbHash $m.packageInventorySha256
    $packages=@('docker-ce','docker-ce-cli','containerd.io','docker-compose-plugin')
    if ($null -eq $m.packagePins -or @($m.packagePins.PSObject.Properties).Count -ne $packages.Count -or
        @($m.packagePins.PSObject.Properties.Name | Where-Object { $_ -cnotin $packages }).Count -ne 0) {
        throw 'Missing exact Docker package pins.'
    }
    foreach ($name in $packages) {
        if ($m.packagePins.$name -isnot [string] -or $m.packagePins.$name -cnotmatch '^[0-9][A-Za-z0-9.+:~_-]{0,127}$') {
            throw 'Invalid exact Debian package version.'
        }
    }
    $required=@('etc/wsl.conf','opt/marb-host/host.py','opt/marb-host/wsl_prepare.py',
        'opt/marb-host/wsl-seed.json','opt/marb-host/services/compose.json','opt/marb-host/services/images.json',
        'opt/marb-host/services/init-role.sh','opt/marb-host/services/init-core-role.sh',
        'etc/systemd/system/marb-stack.service','etc/systemd/system/marb-health.service',
        'etc/systemd/system/marb-health.timer','etc/systemd/system/marb-files-cron.service',
        'etc/systemd/system/marb-files-cron.timer','etc/systemd/system/marb-wsl-prepare.service',
        'etc/systemd/system/marb-stack.service.d/seed.conf')
    if ($null -eq $m.seedSourceSha256 -or @($m.seedSourceSha256.PSObject.Properties).Count -ne $required.Count -or
        @($m.seedSourceSha256.PSObject.Properties.Name | Where-Object { $_ -cnotin $required }).Count -ne 0) {
        throw 'Missing exact lane-03 source inventory.'
    }
    foreach ($name in $required) { Assert-MarbHash $m.seedSourceSha256.$name }
    if ($RootfsTar) {
        Assert-MarbNoReparse $RootfsTar
        $tar=Get-Item -LiteralPath $RootfsTar -Force
        if ($tar.PSIsContainer -or $tar.Length -ne $m.rootfsBytes -or (Get-MarbSha $tar.FullName) -ne $m.rootfsSha256) {
            throw 'WSL rootfs bytes do not match the approved seed manifest.'
        }
    }
    [pscustomobject]@{manifest=$m;manifestSha256=$digest;manifestBytes=$bytes.Length}
}
# Atomic verified staging prevents a partially copied seed being mistaken for
# an approved immutable file after a restart. Never overwrite an existing file.
function Copy-MarbWslSeedFile([string]$Source,[string]$Destination,[string]$Hash,[long]$Length) {
    Assert-MarbNoReparse $Destination
    if (Test-Path -LiteralPath $Destination) {
        $existing=Get-Item -LiteralPath $Destination -Force
        if ($existing.PSIsContainer -or $existing.Length -ne $Length -or (Get-MarbSha $Destination) -ne $Hash) {
            throw 'Existing immutable WSL seed file differs; retain it for explicit inspection.'
        }
        return
    }
    $temporary=$Destination+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
    try {
        Copy-MarbCheckedFile $Source $temporary $Hash $Length
        [IO.File]::Move($temporary,$Destination)
    } finally { if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) } }
}

function Assert-MarbWslIdentity($Binding) {
    if ($null -eq $Binding) { throw 'Missing WSL binding.' }
    if ($Binding.schemaVersion -ne 1 -or $Binding.accountSid -notmatch '^S-1-5-21-\d+-\d+-\d+-\d+$' -or
        -not $Binding.accountName -or $Binding.rootfsSha256 -notmatch '^[a-fA-F0-9]{64}$' -or
        -not $Binding.taskExecutable -or -not $Binding.taskArguments) {
        throw 'Invalid WSL binding.'
    }
    if ($Binding.PSObject.Properties['seedManifestSha256']) {
        Assert-MarbHash $Binding.seedManifestSha256
        if ($Binding.seedManifestPath -ne (Join-Path ([IO.Path]::GetDirectoryName($Binding.rootfsPath)) 'manifest.json') -or
            ($Binding.rootfsBytes -isnot [int] -and $Binding.rootfsBytes -isnot [long]) -or
            $Binding.rootfsBytes -le 0 -or $Binding.rootfsBytes -gt 8GB) { throw 'Invalid immutable seed manifest binding.' }
    }
}
function Assert-MarbWslSameRuntime($Old,$New) {
    $identityKeys=@('accountSid','installPath','rootfsPath','rootfsSha256','statusPath')
    if ($Old.PSObject.Properties['seedManifestSha256'] -or $New.PSObject.Properties['seedManifestSha256']) {
        if (-not $Old.PSObject.Properties['seedManifestSha256'] -or -not $New.PSObject.Properties['seedManifestSha256']) {
            throw 'Existing WSL seed provenance cannot be implicitly replaced.'
        }
        $identityKeys+=@('seedManifestSha256','seedManifestPath','rootfsBytes')
    }
    foreach ($key in $identityKeys) {
        if ([string]$Old.$key -ne [string]$New.$key) { throw 'WSL binding changes runtime ownership or immutable seed.' }
    }
}
function Read-MarbWslBinding($Paths = (Get-MarbPaths)) {
    if (Test-Path -LiteralPath $Paths.WslBinding -PathType Leaf) {
        $journal=Read-MarbJson $Paths.WslBinding 262144
        if ($journal.schemaVersion -ne 1 -or ($null -eq $journal.active -and $null -eq $journal.pending)) {
            throw 'Invalid WSL binding journal.'
        }
        if ($null -ne $journal.active) { Assert-MarbWslIdentity $journal.active }
        if ($null -ne $journal.pending) {
            Assert-MarbWslIdentity $journal.pending
            if ($journal.pending.bindingId -notmatch '^[a-f0-9]{32}$' -or $null -eq $journal.pending.slot) {
                throw 'Invalid pending WSL binding.'
            }
            if ($null -ne $journal.active) {
                Assert-MarbWslSameRuntime $journal.active $journal.pending
                if ($journal.active.taskArguments -eq $journal.pending.taskArguments) { throw 'Duplicate WSL task binding.' }
            }
        }
        return $journal
    }
    $legacy=Join-Path $Paths.WslControl 'worker.json'
    if (Test-Path -LiteralPath $legacy -PathType Leaf) {
        $config=Read-MarbJson $legacy 65536
        Assert-MarbWslIdentity $config
        return [pscustomobject]@{ schemaVersion=1;active=$config;pending=$null }
    }
    [pscustomobject]@{ schemaVersion=1;active=$null;pending=$null }
}
function Get-MarbWslTask {
    # Enumerate the root so access/provider errors are not conflated with a missing task.
    $tasks=@(Get-ScheduledTask -TaskPath '\' -ErrorAction Stop | Where-Object TaskName -eq 'MarbWslRuntime')
    if ($tasks.Count -gt 1) { throw 'Ambiguous Marb WSL task.' }
    if ($tasks.Count -eq 1) { $tasks[0] }
}
function Resolve-MarbWslTaskBinding($Task,$Journal) {
    if ($null -eq $Task) { return $null }
    if (@($Task.Actions).Count -ne 1 -or [string]$Task.Principal.LogonType -ne 'Password' -or
        [string]$Task.Principal.RunLevel -ne 'Limited') { throw 'Unexpected WSL task identity or action count.' }
    $matched=@(@($Journal.active,$Journal.pending) | Where-Object {
        $null -ne $_ -and $Task.Actions[0].Execute -eq $_.taskExecutable -and
        $Task.Actions[0].Arguments -ceq $_.taskArguments -and
        $Task.Principal.UserId -in @($_.accountName,$_.accountSid)
    })
    if ($matched.Count -ne 1) { throw 'WSL task does not match either journaled binding. Refusing to control it.' }
    $matched[0]
}
function Get-MarbWslInstanceCount([string]$TaskName = 'MarbWslRuntime') {
    if ($TaskName -notmatch '^[A-Za-z0-9_.-]{1,80}$') { throw 'Invalid task name.' }
    $scheduler=New-Object -ComObject 'Schedule.Service'
    $folder=$null; $registered=$null; $instances=$null
    try {
        $scheduler.Connect()
        $folder=$scheduler.GetFolder('\')
        $registered=$folder.GetTask($TaskName)
        $instances=$registered.GetInstances(0)
        [int]$instances.Count
    } finally {
        foreach ($item in @($instances,$registered,$folder,$scheduler)) {
            if ($null -ne $item -and [Runtime.InteropServices.Marshal]::IsComObject($item)) {
                [void][Runtime.InteropServices.Marshal]::ReleaseComObject($item)
            }
        }
    }
}
# Root ACL of a delegated subtree must remain owned by administrators/SYSTEM.
# The designated account may have only the exact allowed permissions, not ownership.
function Set-MarbDelegatedDirectory([string]$Path,[Security.Principal.SecurityIdentifier]$Sid,
    [Security.AccessControl.FileSystemRights]$Rights) {
    Assert-MarbNoReparse $Path
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { throw 'Delegated directory missing.' }
    $acl=Get-MarbDirectoryAcl $Path
    if (-not $acl.AreAccessRulesProtected -or
        $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin @($script:AdminsSid.Value,$script:SystemSid.Value)) {
        throw 'Unexpected delegated directory owner or inherited ACL.'
    }
    $allowed=[int]($Rights -bor [Security.AccessControl.FileSystemRights]::Synchronize)
    foreach ($rule in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq 'Allow') {
            if ($rule.IdentityReference.Value -notin @($script:AdminsSid.Value,$script:SystemSid.Value,$Sid.Value)) {
                throw 'Unexpected delegated-directory grant.'
            }
            if ($rule.IdentityReference.Value -eq $Sid.Value -and
                ([int]$rule.FileSystemRights -band (-bnot $allowed)) -ne 0) {
                throw 'Existing runtime account access exceeds requested rights.'
            }
        }
    }
    $acl.SetAccessRule([Security.AccessControl.FileSystemAccessRule]::new($Sid,$Rights,'ContainerInherit,ObjectInherit','None','Allow'))
    Set-MarbDirectoryAcl $Path $acl
}
function Test-MarbWslStopAck($Request,$Ack) {
    return ($null -ne $Request -and $null -ne $Ack -and $Request.nonce -match '^[a-f0-9]{32}$' -and
        $Ack.nonce -ceq $Request.nonce -and $Ack.stopped -is [bool] -and $Ack.stopped)
}
function Request-MarbWslStop {
    $paths=Get-MarbPaths
    $journal=Read-MarbWslBinding $paths
    $task=Get-MarbWslTask
    if ($null -eq $task) {
        if ($null -ne $journal.active -or $null -ne $journal.pending) {
            throw 'Owned WSL binding exists but task is missing; runtime stop cannot be certified.'
        }
        return
    }
    [void](Resolve-MarbWslTaskBinding $task $journal)
    $stopPath=Join-Path $paths.WslControl 'stop.json'
    $ackPath=Join-Path $paths.WslStatus 'stopped.json'
    # An already disabled, quiesced task need not be restarted just to repeat an uninstall.
    if ([string]$task.State -eq 'Disabled' -and (Get-MarbWslInstanceCount) -eq 0) {
        try {
            if (Test-MarbWslStopAck (Read-MarbJson $stopPath 4096) (Read-MarbJson $ackPath 4096)) { return }
        } catch { Write-Verbose 'No valid prior stop acknowledgement.' }
    }
    $request=@{nonce=[Guid]::NewGuid().ToString('N')}
    Write-MarbJson $stopPath $request
    Enable-ScheduledTask -InputObject $task -ErrorAction Stop | Out-Null
    Start-ScheduledTask -TaskName 'MarbWslRuntime' -TaskPath '\' -ErrorAction Stop
    $timer=[Diagnostics.Stopwatch]::StartNew()
    do {
        $acked=$false
        try { $acked=Test-MarbWslStopAck $request (Read-MarbJson $ackPath 4096) }
        catch { Write-Verbose 'Waiting for WSL stop acknowledgement.' }
        if ($acked) {
            # Keep the stop sentinel present even if a periodic trigger raced this check.
            # Disable scheduling, then independently wait for *all* registered instances.
            $current=Get-MarbWslTask
            if ($null -eq $current) { throw 'WSL task disappeared during stop.' }
            [void](Resolve-MarbWslTaskBinding $current $journal)
            Disable-ScheduledTask -InputObject $current -ErrorAction Stop | Out-Null
            while ($timer.Elapsed.TotalSeconds -lt 1450) {
                $current=Get-MarbWslTask
                if ($null -eq $current) { throw 'WSL task disappeared during stop.' }
                [void](Resolve-MarbWslTaskBinding $current $journal)
                if ([string]$current.State -eq 'Disabled' -and (Get-MarbWslInstanceCount) -eq 0) { return }
                Start-Sleep -Seconds 2
            }
            break
        }
        Start-Sleep -Seconds 2
    } while ($timer.Elapsed.TotalSeconds -lt 1450)
    throw 'WSL stop not confirmed. Data, stop sentinel and bindings retained; retry or inspect locally.'
}
Export-ModuleMember -Function *-Marb*
