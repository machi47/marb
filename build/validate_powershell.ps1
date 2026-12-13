param([Parameter(Mandatory=$true)][string]$Root)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$roots = @('deployment/windows', 'tests/windows')
$count = 0
$failures = 0
foreach ($relative in $roots) {
    $directory = Join-Path $Root $relative
    if (!(Test-Path -LiteralPath $directory -PathType Container)) { continue }
    foreach ($file in Get-ChildItem -LiteralPath $directory -Filter '*.ps1' -File -Recurse) {
        $tokens = $null
        $errors = $null
        $null = [System.Management.Automation.Language.Parser]::ParseFile($file.FullName, [ref]$tokens, [ref]$errors)
        $count++
        foreach ($errorItem in $errors) {
            Write-Output ("{0}:{1}: {2}" -f $file.Name,$errorItem.Extent.StartLineNumber,$errorItem.Message)
            $failures++
        }
    }
}
Write-Output ("Parsed {0} PowerShell scripts; {1} errors. Syntax only, no installation." -f $count,$failures)
if ($count -eq 0 -or $failures -ne 0) { exit 1 }
