param(
    [Parameter(Mandatory)][string]$Scenario,
    [Parameter(Mandatory)][string]$Output,
    [ValidateRange(5,300)][int]$Seconds = 35,
    [string[]]$Games = @('vodka','GTA5','GTA5_Enhanced')
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $Output
if ($root) { New-Item -ItemType Directory -Force -Path $root | Out-Null }
$counters = 'Win32_PerfFormattedData_GPUPerformanceCounters_'
$end = (Get-Date).AddSeconds($Seconds)
do {
    $tick = [DateTimeOffset]::UtcNow.ToString('o')
    $processes = Get-Process -Name (@('DualPlay','dwm') + $Games) -ErrorAction SilentlyContinue
    $memory = Get-CimInstance ($counters + 'GPUProcessMemory')
    $engines = Get-CimInstance ($counters + 'GPUEngine')
    $adapter = Get-CimInstance ($counters + 'GPUAdapterMemory')
    $clocks = if (Get-Command nvidia-smi -ErrorAction SilentlyContinue) {
        & nvidia-smi --query-gpu=clocks.current.graphics,clocks.current.memory,utilization.gpu,memory.used,memory.total --format=csv,noheader,nounits 2>$null
    }
    foreach ($process in $processes) {
        $prefix = "pid_$($process.Id)_*"
        $data = $memory | Where-Object Name -Like $prefix
        $active = $engines | Where-Object { $_.Name -like $prefix -and $_.UtilizationPercentage -gt 0 }
        $title = if ($process.ProcessName -in $Games) { $process.MainWindowTitle } else { '' }
        $reportedFps = if ($title -match '(\d+(?:\.\d+)?)\s+fps\b') { $Matches[1] }
        [pscustomobject]@{
            Utc = $tick
            Scenario = $Scenario
            Process = $process.ProcessName
            PID = $process.Id
            EngineReportedFps = $reportedFps
            CPUSeconds = $process.CPU
            PrivateMiB = [math]::Round($process.PrivateMemorySize64 / 1MB, 1)
            WorkingSetMiB = [math]::Round($process.WorkingSet64 / 1MB, 1)
            DedicatedMiB = [math]::Round(($data | Measure-Object DedicatedUsage -Sum).Sum / 1MB, 1)
            SharedMiB = [math]::Round(($data | Measure-Object SharedUsage -Sum).Sum / 1MB, 1)
            Engines = (($active | ForEach-Object { ($_.Name -split 'engtype_', 2)[1] + '=' + $_.UtilizationPercentage }) -join '|')
            AdapterDedicatedMiB = [math]::Round(($adapter | Measure-Object DedicatedUsage -Sum).Sum / 1MB, 1)
            NvidiaGraphicsMHzMemoryMHzLoadVram = ($clocks -join '|')
        } | Export-Csv -Append -LiteralPath $Output
    }
    Start-Sleep -Seconds 2
} while ((Get-Date) -lt $end)
