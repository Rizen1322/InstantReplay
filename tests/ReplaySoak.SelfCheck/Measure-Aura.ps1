# Windows PowerShell 5.1+ or PowerShell 7. Attach only to the specified test process.
# No capture, application launch, settings changes, or uploads.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateRange(1, 2147483647)] [int]$ProcessId,
    [Parameter(Mandatory)] [string]$OutputPath,
    [ValidateRange(1, 86400)] [int]$Seconds = 600
)
$ErrorActionPreference = 'Stop'
$process = Get-Process -Id $ProcessId
$start = $process.StartTime
$clock = [Diagnostics.Stopwatch]::StartNew()
$lastCpu = $process.TotalProcessorTime.TotalSeconds
$lastTime = 0.0
$engineAvailable = $true
$memoryAvailable = $true
$pattern = 'pid_' + $ProcessId + '_*'
$cores = [Environment]::ProcessorCount
$stream = [IO.File]::Open([IO.Path]::GetFullPath($OutputPath), [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::Read)
$writer = [IO.StreamWriter]::new($stream)
try {
    $header = $true
    do {
        $delay = [Math]::Min(1.0, $Seconds - $clock.Elapsed.TotalSeconds)
        if ($delay -gt 0) { Start-Sleep -Milliseconds ([int][Math]::Ceiling(1000 * $delay)) }
        $process.Refresh()
        if ($process.HasExited -or $process.StartTime -ne $start) { break }
        $time = $clock.Elapsed.TotalSeconds
        $total = $process.TotalProcessorTime.TotalSeconds
        $cpu = 100.0 * ($total - $lastCpu) / ($time - $lastTime)
        $lastTime = $time
        $lastCpu = $total
        $row = [ordered]@{
            utc = [DateTime]::UtcNow.ToString('o')
            pid = $ProcessId
            elapsed_s = [Math]::Round($time, 3)
            cpu_one_core_pct = [Math]::Round($cpu, 3)
            cpu_machine_pct = [Math]::Round($cpu / $cores, 3)
            private_bytes = $process.PrivateMemorySize64
            rss_bytes = $process.WorkingSet64
            handles = $process.HandleCount
            threads = $process.Threads.Count
            gpu_videoencode_max_pct = $null
            gpu_3d_max_pct = $null
            gpu_copy_max_pct = $null
            dedicated_bytes = $null
            shared_bytes = $null
        }
        # The maximum across matching engines avoids adding percentages for unrelated nodes.
        if ($engineAvailable) {
            try {
                $engines = Get-CimInstance -ClassName Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine -Filter "Name LIKE 'pid_$($ProcessId)_%'" |
                    Where-Object { $_.Name -like $pattern }
                foreach ($kind in 'videoencode', '3d', 'copy') {
                    $match = @($engines | Where-Object { $_.Name -like "*_engtype_$kind" })
                    if ($match.Count) {
                        $row["gpu_$($kind)_max_pct"] = ($match | Measure-Object -Property UtilizationPercentage -Maximum).Maximum
                    }
                }
            } catch {
                $engineAvailable = $false
                Write-Warning "GPU engine counters unavailable. $($_.Exception.Message)"
            }
        }
        if ($memoryAvailable) {
            try {
                $memory = @(Get-CimInstance -ClassName Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory -Filter "Name LIKE 'pid_$($ProcessId)_%'" |
                    Where-Object { $_.Name -like $pattern })
                if ($memory.Count) {
                    $row.dedicated_bytes = ($memory | Measure-Object -Property DedicatedUsage -Sum).Sum
                    $row.shared_bytes = ($memory | Measure-Object -Property SharedUsage -Sum).Sum
                }
            } catch {
                $memoryAvailable = $false
                Write-Warning "GPU memory counters unavailable. $($_.Exception.Message)"
            }
        }
        $lines = [pscustomobject]$row | ConvertTo-Csv -NoTypeInformation
        if ($header) { $writer.WriteLine($lines[0]); $header = $false }
        $writer.WriteLine($lines[1])
        $writer.Flush()
    } while ($clock.Elapsed.TotalSeconds -lt $Seconds)
} finally {
    $writer.Dispose()
    $process.Dispose()
}
