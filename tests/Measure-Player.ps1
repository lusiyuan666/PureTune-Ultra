# Read-only sampler for one explicitly selected PureTune player. Pipeline output only.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][int] $PlayerId,
    [ValidateRange(1,3600)][int] $Samples = 30,
    [switch] $Detailed
)
$ErrorActionPreference = 'Stop'
$player = Get-Process -Id $PlayerId
if ($player.ProcessName -ne 'PureTune') { throw 'Choose the PureTune player process.' }
$timer = [Diagnostics.Stopwatch]::StartNew()
$time = 0.0
$cpu = $player.TotalProcessorTime.TotalSeconds
try {
    for ($i = 0; $i -lt $Samples; $i++) {
        Start-Sleep -Milliseconds 1000
        $player.Refresh()
        if ($player.HasExited) { break }
        $now = $timer.Elapsed.TotalSeconds
        $total = $player.TotalProcessorTime.TotalSeconds
        $core = ($total - $cpu) * 100 / ($now - $time)
        $cpu = $total
        $time = $now
        $row = [ordered]@{
            Seconds = [math]::Round($now, 2)
            CpuPct = [math]::Round($core / [Environment]::ProcessorCount, 3)
            CorePct = [math]::Round($core, 2)
            WorkingMiB = [math]::Round($player.WorkingSet64 / 1MB, 1)
            PrivateCommitMiB = [math]::Round($player.PrivateMemorySize64 / 1MB, 1)
            Handles = $player.HandleCount
        }
        if ($Detailed) {
            # Optional counters can be missing. Empty is distinct from zero.
            $row.PrivateWorkingMiB = $null
            $row.PeakGpuEnginePct = $null
            try {
                $sample = Get-CimInstance -ClassName Win32_PerfFormattedData_PerfProc_Process -Filter "IDProcess=$PlayerId" -OperationTimeoutSec 3
                if ($null -ne $sample.WorkingSetPrivate) {
                    $row.PrivateWorkingMiB = [math]::Round($sample.WorkingSetPrivate / 1MB, 1)
                }
            } catch { Write-Verbose 'Private working set unavailable' }
            try {
                $engines = Get-CimInstance -ClassName Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine -Filter "Name LIKE 'pid[_]$PlayerId[_]%'" -OperationTimeoutSec 3
                if ($engines) { $row.PeakGpuEnginePct = ($engines | Measure-Object UtilizationPercentage -Maximum).Maximum }
            } catch { Write-Verbose 'GPU engine counter unavailable' }
        }
        [pscustomobject] $row
    }
} finally { $player.Dispose() }
