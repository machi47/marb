#Requires -Version 5.1
[CmdletBinding(SupportsShouldProcess)]
param()
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Marb.Install.psm1') -Force
Assert-MarbAdmin
$p = Get-MarbPreflight
if (-not $p.supportedWindows -or -not $p.x64) { throw 'Windows 11 x64 required.' }
foreach ($name in @('Microsoft-Windows-Subsystem-Linux','VirtualMachinePlatform')) {
    if ((Get-WindowsOptionalFeature -Online -FeatureName $name).State -ne 'Enabled' -and
        $PSCmdlet.ShouldProcess($name,'Enable Windows optional feature without restarting')) {
        Enable-WindowsOptionalFeature -Online -FeatureName $name -All -NoRestart
    }
}
Write-Output 'No reboot requested automatically. Inspect feature state/restart requirement, reboot explicitly if needed, and install an approved WSL release before registration.'
