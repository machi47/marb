#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Origin,
    [Parameter(Mandatory)][string[]]$BindAddress,
    [ValidatePattern('^[A-Za-z0-9_.-]{1,80}$')][string]$GatewayServiceName='MarbGateway',
    [Guid]$ExpectedServerId=[Guid]::Empty
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1') -Force
Assert-MarbAdmin
$paths=Get-MarbPaths
$mutex=[Threading.Mutex]::new($false,'Global\MarbInstall.v1')
$locked=$false
function Get-LeafDigest($Certificate) {
    $hash=[Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($hash.ComputeHash($Certificate.RawData)).Replace('-','').ToLowerInvariant() }
    finally { $hash.Dispose() }
}
try {
    try { $locked=$mutex.WaitOne([TimeSpan]::FromSeconds(10)) } catch [Threading.AbandonedMutexException] { $locked=$true }
    if (-not $locked) { throw 'Another lifecycle operation is active.' }
    Assert-MarbPrivateDirectory $paths.State
    Assert-MarbPrivateDirectory $paths.Program
    $state=Read-MarbJson $paths.Journal
    if (-not $state.installed -or $null -ne $state.pending) { throw 'Settled host install required.' }
    $exe=Test-MarbSlot $state.active
    $service=Get-CimInstance Win32_Service -Filter "Name='$GatewayServiceName'" -OperationTimeoutSec 15
    $identity="NT SERVICE\$GatewayServiceName"
    if ($null -eq $service -or $service.StartName -ne $identity) {
        throw 'Register the approved gateway under its dedicated NT SERVICE virtual account first.'
    }
    $sid=([Security.Principal.NTAccount]::new($identity)).Translate([Security.Principal.SecurityIdentifier])
    $ingress=Join-Path $paths.State 'ingress'
    $bindingPath=Join-Path $ingress 'binding.json'
    $pendingPath=Join-Path $paths.State 'ingress-pending.json'
    $requested=[pscustomobject]@{schemaVersion=1;origin=$Origin;bindAddresses=@($BindAddress)
        fingerprint=('0'*64);gatewaySid=$sid.Value;expectedServerId=$(if ($ExpectedServerId -eq [Guid]::Empty) {$null} else {$ExpectedServerId.ToString()})}
    function Assert-RequestMatches($Existing) {
        foreach ($property in @('origin','gatewaySid','expectedServerId')) {
            if ([string]$Existing.$property -ne [string]$requested.$property) { throw 'Ingress identity differs; no implicit rotation or identity replacement.' }
        }
        if ((@($Existing.bindAddresses) -join '|') -ne (@($requested.bindAddresses) -join '|')) {
            throw 'Ingress addresses differ; no implicit reconfiguration.'
        }
    }
    function Grant-DescriptorRead {
        Assert-MarbNoReparse $ingress
        $acl=Get-Acl -LiteralPath $ingress
        $admins=[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
        $system=[Security.Principal.SecurityIdentifier]::new('S-1-5-18')
        if (-not $acl.AreAccessRulesProtected -or $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin @($admins.Value,$system.Value)) {
            throw 'Unexpected ingress directory ownership.'
        }
        foreach ($rule in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
            if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin @($admins.Value,$system.Value,$sid.Value)) {
                throw 'Unexpected ingress directory grant.'
            }
        }
        $acl.SetAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
        Set-Acl -LiteralPath $ingress -AclObject $acl
    }
    if (Test-Path -LiteralPath $bindingPath -PathType Leaf) {
        $binding=Read-MarbJson $bindingPath 65536
        Assert-RequestMatches $binding
        & $exe validate-ingress $bindingPath | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Existing leaf invalid or unavailable; do not regenerate.' }
        Grant-DescriptorRead
        if (Test-Path -LiteralPath $pendingPath -PathType Leaf) { Remove-Item -LiteralPath $pendingPath }
        $binding | ConvertTo-Json -Depth 6
        return
    }
    Initialize-MarbDirectory $ingress
    if (Test-Path -LiteralPath $pendingPath -PathType Leaf) {
        $pending=Read-MarbJson $pendingPath 65536
        if ($pending.schemaVersion -ne 1 -or $pending.id -notmatch '^[a-f0-9]{32}$') { throw 'Invalid ingress creation journal.' }
        Assert-RequestMatches $pending.binding
    } else {
        $pending=[pscustomobject]@{schemaVersion=1;id=[Guid]::NewGuid().ToString('N');binding=$requested}
        # Do not persist an invalid first request as an unrecoverable pending identity.
        $initialPath=Join-Path $paths.State ('ingress-preflight-'+$pending.id+'.json')
        try {
            Write-MarbJson $initialPath $pending.binding
            & $exe validate-ingress-config $initialPath | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'Invalid initial ingress binding.' }
            Write-MarbJson $pendingPath $pending
        } finally { if (Test-Path -LiteralPath $initialPath -PathType Leaf) { Remove-Item -LiteralPath $initialPath } }
    }
    $validationPath=Join-Path $paths.State ("ingress-validate-"+$pending.id+".json")
    try {
        Write-MarbJson $validationPath $pending.binding
        & $exe validate-ingress-config $validationPath | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Invalid ingress origin/address configuration.' }
        $friendly='Marb local ingress '+$pending.id
        $certs=@(Get-ChildItem Cert:\LocalMachine\My | Where-Object FriendlyName -ceq $friendly)
        if ($certs.Count -gt 1) { throw 'Ambiguous pending ingress certificate.' }
        if ($certs.Count -eq 0) {
            if ($pending.binding.fingerprint -ne ('0'*64)) { throw 'Previously created leaf missing; no implicit regeneration.' }
            $uri=[Uri]$Origin
            $hostName=$uri.IdnHost.Trim('[',']')
            $ip=$null
            $san=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            if ([Net.IPAddress]::TryParse($hostName,[ref]$ip)) { [void]$san.Add('IPAddress='+$ip.ToString()) }
            else {
                if ($hostName -notmatch '^[A-Za-z0-9.-]{1,253}$') { throw 'Unsafe DNS SAN.' }
                [void]$san.Add('DNS='+$hostName)
            }
            foreach ($address in $BindAddress) { [void]$san.Add('IPAddress='+([Net.IPAddress]::Parse($address)).ToString()) }
            # PKI cmdlet applies the descriptor directly to the private key.
            $acl=[Security.AccessControl.FileSecurity]::new()
            $acl.SetAccessRuleProtection($true,$false)
            foreach ($principal in @('S-1-5-18','S-1-5-32-544')) {
                $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
                    [Security.Principal.SecurityIdentifier]::new($principal),'FullControl','Allow'))
            }
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'Read','Allow'))
            $parameters=@{Type='SSLServerAuthentication';Subject='CN=Marb local gateway';FriendlyName=$friendly
                CertStoreLocation='Cert:\LocalMachine\My';Provider='Microsoft Software Key Storage Provider'
                KeyAlgorithm='RSA';KeyLength=3072;HashAlgorithm='SHA256';KeyExportPolicy='NonExportable'
                KeyUsage=@('DigitalSignature','KeyEncipherment');SecurityDescriptor=$acl
                TextExtension=@('2.5.29.17={text}'+($san -join '&'));NotAfter=(Get-Date).AddYears(1)}
            $certificate=New-SelfSignedCertificate @parameters
        } else { $certificate=$certs[0] }
        try {
            $fingerprint=Get-LeafDigest $certificate
            if ($pending.binding.fingerprint -ne ('0'*64) -and $pending.binding.fingerprint -ne $fingerprint) {
                throw 'Pending certificate fingerprint changed.'
            }
            $pending.binding.fingerprint=$fingerprint
            Write-MarbJson $pendingPath $pending
            Write-MarbJson $validationPath $pending.binding
            & $exe validate-ingress $validationPath | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'Created certificate did not pass machine key and SAN verification.' }
            Write-MarbJson $bindingPath $pending.binding
            Grant-DescriptorRead
            Remove-Item -LiteralPath $pendingPath
            $pending.binding | ConvertTo-Json -Depth 6
        } finally { $certificate.Dispose() }
    } finally {
        if (Test-Path -LiteralPath $validationPath -PathType Leaf) { Remove-Item -LiteralPath $validationPath }
    }
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
