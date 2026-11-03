[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('desktop', 'console')]
    [string]$Presentation,

    [Parameter(Mandatory)]
    [ValidatePattern('^[A-Za-z0-9 _.-]{1,48}$')]
    [string]$Screen,

    [ValidateRange(1, 3600)]
    [int]$DurationSeconds = 60,

    [ValidateRange(0, 300)]
    [int]$WarmupSeconds = 15,

    [int]$ProcessId = 0
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot

if ($ProcessId -gt 0) {
    $targetProcess = Get-Process -Id $ProcessId -ErrorAction Stop
} else {
    $launcherProcesses = @(Get-Process -Name 'LauncherLess' -ErrorAction SilentlyContinue)
    $targetProcess = $launcherProcesses |
        Where-Object { $_.MainWindowHandle -ne 0 } |
        Select-Object -First 1
    if (-not $targetProcess -and $launcherProcesses.Count -eq 1) {
        $targetProcess = $launcherProcesses[0]
    }
}

if (-not $targetProcess) {
    throw 'No se encontró una ventana de LauncherLess. Abre la presentación que vas a medir y vuelve a ejecutar el comando.'
}

$gpuClass = 'Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine'
if (-not (Get-CimClass -Namespace root/cimv2 -ClassName $gpuClass -ErrorAction SilentlyContinue)) {
    throw 'Este equipo no expone los contadores de GPU de Windows; no se creó ningún archivo de medición.'
}

$safeScreen = $Screen -replace '[^A-Za-z0-9_.-]+', '-'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$outputDirectory = Join-Path $repositoryRoot 'artifacts/performance'
$outputPath = Join-Path $outputDirectory "gpu-$Presentation-$safeScreen-$stamp.csv"
New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null

Write-Host "Ventana: $($targetProcess.MainWindowTitle) (PID $($targetProcess.Id))"
Write-Host "Presentación: $Presentation · pantalla: $Screen"
Write-Host "Deja la pantalla quieta durante la captura. Pulsa Intro para empezar."
[void](Read-Host)
if ($WarmupSeconds -gt 0) {
    Write-Host "Estabilizando durante $WarmupSeconds s..."
    Start-Sleep -Seconds $WarmupSeconds
}

$rows = [System.Collections.Generic.List[object]]::new()
$clock = [System.Diagnostics.Stopwatch]::StartNew()
$previousElapsed = $clock.Elapsed.TotalSeconds
$previousCpuSeconds = $null
$targetId = $targetProcess.Id

while ($clock.Elapsed.TotalSeconds -lt $DurationSeconds) {
    $processes = @(Get-CimInstance -Namespace root/cimv2 -ClassName Win32_Process)
    $processIds = [System.Collections.Generic.HashSet[int]]::new()
    $pending = [System.Collections.Generic.Queue[int]]::new()
    $pending.Enqueue($targetId)
    while ($pending.Count -gt 0) {
        $parentId = $pending.Dequeue()
        if (-not $processIds.Add($parentId)) { continue }
        foreach ($child in $processes | Where-Object { $_.ParentProcessId -eq $parentId }) {
            $pending.Enqueue([int]$child.ProcessId)
        }
    }

    $now = $clock.Elapsed.TotalSeconds
    $deltaSeconds = [math]::Max(.001, $now - $previousElapsed)
    $previousElapsed = $now
    $ownedProcesses = @($processes | Where-Object { $processIds.Contains([int]$_.ProcessId) })
    $cpuSeconds = ($ownedProcesses | Measure-Object -Property KernelModeTime -Sum).Sum
    $cpuSeconds += ($ownedProcesses | Measure-Object -Property UserModeTime -Sum).Sum
    $cpuSeconds = [double]$cpuSeconds / 10000000
    $cpuPercent = if ($null -eq $previousCpuSeconds) { $null } else {
        [math]::Round(100 * ($cpuSeconds - $previousCpuSeconds) / $deltaSeconds / [Environment]::ProcessorCount, 2)
    }
    $previousCpuSeconds = $cpuSeconds
    $workingSetMb = [math]::Round((($ownedProcesses | Measure-Object -Property WorkingSetSize -Sum).Sum / 1MB), 1)

    $gpu = @(Get-CimInstance -Namespace root/cimv2 -ClassName $gpuClass -ErrorAction SilentlyContinue)
    $gpu3dTotal = 0.0
    foreach ($engine in $gpu) {
        if ($engine.Name -match '^pid_(?<ProcessId>\d+)_.*engtype_3D$' -and $processIds.Contains([int]$Matches.ProcessId)) {
            $gpu3dTotal += [double]$engine.UtilizationPercentage
        }
    }
    $gpu3d = [math]::Round($gpu3dTotal, 2)

    $rows.Add([pscustomobject]@{
        TimestampLocal = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        Presentation = $Presentation
        Screen = $Screen
        RootProcessId = $targetId
        RelatedProcessCount = $ownedProcesses.Count
        Gpu3DEnginePercent = $gpu3d
        CpuPercentOfMachine = $cpuPercent
        WorkingSetMb = $workingSetMb
    })
    Write-Progress -Activity 'Midiendo LauncherLess' -Status "$([math]::Min($DurationSeconds, [int]$now)) / $DurationSeconds s · GPU 3D $gpu3d%" -PercentComplete ([math]::Min(100, 100 * $now / $DurationSeconds))
    Start-Sleep -Milliseconds 750
}

$rows | Export-Csv -LiteralPath $outputPath -NoTypeInformation -Encoding UTF8
Write-Progress -Activity 'Midiendo LauncherLess' -Completed
$summary = $rows | Measure-Object -Property Gpu3DEnginePercent -Average -Maximum
Write-Host "Muestras: $($rows.Count) · GPU 3D medio: $([math]::Round($summary.Average, 2))% · máximo: $($summary.Maximum)%"
Write-Host "CSV: $outputPath"
