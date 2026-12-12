#Requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputDirectory,[Parameter(Mandatory)][string]$Version)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if ($Version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+(-[A-Za-z0-9.-]+)?$' -or $Version.Length -gt 50) { throw 'Use a semantic version.' }
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Output directory must not exist.' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$project = Join-Path $repo 'src\host\Marb.Host.Windows\Marb.Host.Windows.csproj'
[void](New-Item -ItemType Directory -Path $OutputDirectory)
$out = (Resolve-Path -LiteralPath $OutputDirectory).Path
& dotnet publish $project -c Release -r win-x64 --self-contained true -p:Version=$Version -o $out
if ($LASTEXITCODE -ne 0) { throw 'Host publish failed; output is not an installable bundle.' }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Marb.Wsl.Worker.ps1') -Destination $out
$files = @(Get-ChildItem -LiteralPath $out -File -Recurse | Sort-Object FullName | ForEach-Object {
    @{ path=$_.FullName.Substring($out.Length+1).Replace('\','/'); length=$_.Length
       sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
})
$manifest = @{ schemaVersion=1; version=$Version; runtime='win-x64'; hostConfigSchema=1; dataSchema=1; files=$files }
$path = Join-Path $out 'release.json'
[IO.File]::WriteAllText($path,($manifest | ConvertTo-Json -Depth 8 -Compress),[Text.UTF8Encoding]::new($false))
[pscustomobject]@{ directory=$out; manifestSha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
    productionSigned=$false; warning='Developer bundle only. Authenticate the manifest digest independently before installing.' }
