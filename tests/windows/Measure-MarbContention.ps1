#Requires -Version 5.1
[CmdletBinding()]
param([ValidateRange(10,1800)][int]$Seconds=120,[ValidateSet('baseline','balanced','gaming','paused')][string]$Phase,[Parameter(Mandatory)][string]$OutputPath)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if (Test-Path -LiteralPath $OutputPath) { throw 'Refusing to overwrite measurements.' }
# No user process names, hardware serials, provider URLs or private paths in the report.
$rows=[Collections.Generic.List[object]]::new()
$timer=[Diagnostics.Stopwatch]::StartNew()
while ($timer.Elapsed.TotalSeconds -lt $Seconds) {
    $cpu=$null; $diskBytes=$null; $diskQueue=$null; $gpu=$null
    try { $cpu=(Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'" -OperationTimeoutSec 4).PercentProcessorTime } catch {}
    try {
        $disk=Get-CimInstance Win32_PerfFormattedData_PerfDisk_PhysicalDisk -Filter "Name='_Total'" -OperationTimeoutSec 4
        $diskBytes=$disk.DiskBytesPersec; $diskQueue=$disk.CurrentDiskQueueLength
    } catch {}
    try {
        $gpuData=@(Get-CimInstance Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine -OperationTimeoutSec 4)
        if ($gpuData.Count -gt 0) { $gpu=($gpuData | Measure-Object UtilizationPercentage -Maximum).Maximum }
    } catch {}
    $rows.Add([pscustomobject]@{ elapsedSeconds=[Math]::Round($timer.Elapsed.TotalSeconds,2); cpuPercent=$cpu
        diskBytesPerSecond=$diskBytes; diskQueueDepth=$diskQueue; maxGpuEnginePercent=$gpu })
    Start-Sleep -Seconds 2
}
$data=[ordered]@{ schemaVersion=1; phase=$Phase; samples=$rows.ToArray(); gpuMeaning='maximum individual engine utilization, not device-wide GPU percent'
    gameFrameTimes='separate game benchmark or approved PresentMon capture required' }
$bytes=[Text.UTF8Encoding]::new($false).GetBytes(($data | ConvertTo-Json -Depth 6))
$out=[IO.FileStream]::new($OutputPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
try { $out.Write($bytes,0,$bytes.Length);$out.Flush($true) } finally { $out.Dispose() }
