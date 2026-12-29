<#
.SYNOPSIS
    Phase 1 real-host performance benchmark for Lu-memo (Windows 10/11 x64).
    Measures 5-run median cold start, 6-note docked working set (including any child processes), and idle CPU%.
#>
param(
    [string]$ExePath = "$PSScriptRoot\..\src\LuMemo.App\bin\Release\net10.0-windows\LuMemo.exe",
    [int]$ColdStartRuns = 5,
    [int]$IdleSampleSeconds = 15
)

$ErrorActionPreference = "Stop"
$ExePath = (Resolve-Path $ExePath).Path
$benchWorkspace = Join-Path $env:TEMP "lumemo-bench-workspace"
if (Test-Path $benchWorkspace) { Remove-Item -Recurse -Force $benchWorkspace }

$os = Get-CimInstance Win32_OperatingSystem
$cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
$dotnetVer = (& "C:\Program Files\dotnet\dotnet.exe" --version)

Write-Output "=== Lu-memo Phase 1 Performance Benchmark ==="
Write-Output "OS: $($os.Caption) $($os.Version)"
Write-Output "CPU: $($cpu.Name) ($($cpu.NumberOfLogicalProcessors) logical cores)"
Write-Output ".NET SDK: $dotnetVer"
Write-Output "Binary: $ExePath"
Write-Output ""

# 1. Cold-start benchmark (5 runs, using fresh 6-note workspace)
$startupSamples = @()
for ($i = 1; $i -le $ColdStartRuns; $i++) {
    $outFile = Join-Path $env:TEMP "lumemo-startup-$i.txt"
    if (Test-Path $outFile) { Remove-Item $outFile -Force }

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $proc = Start-Process -FilePath $ExePath -ArgumentList "--workspace", $benchWorkspace, "--benchmark-startup", "--benchmark-out", $outFile -PassThru
    $proc.WaitForExit(15000) | Out-Null
    $sw.Stop()

    if (Test-Path $outFile) {
        $raw = Get-Content $outFile -Raw
        if ($raw -match 'STARTUP_MS=(\d+);WORKING_SET_MB=([\d\.]+)') {
            $ms = [int]$Matches[1]
            $startupSamples += $ms
            Write-Output ("Run #{0}: internal_to_idle={1} ms, wall_total={2} ms, ws_at_idle={3} MB" -f $i, $ms, $sw.ElapsedMilliseconds, $Matches[2])
        }
        Remove-Item $outFile -Force
    }
}

$sorted = $startupSamples | Sort-Object
$medianStart = $sorted[[int]([Math]::Floor($sorted.Count / 2))]
Write-Output ("Cold Start Median ({0} runs): {1} ms  [Target <= 1500 ms]" -f $ColdStartRuns, $medianStart)
Write-Output ""

# 2. Resident Memory & Idle CPU (6 notes loaded, docked-only idle state)
$idleProc = Start-Process -FilePath $ExePath -ArgumentList "--workspace", $benchWorkspace, "--docked-only" -PassThru
Start-Sleep -Seconds 3

$noteCount = (Get-ChildItem (Join-Path $benchWorkspace "notes") -Filter "*.md").Count
$childProcs = Get-CimInstance Win32_Process -Filter "ParentProcessId = $($idleProc.Id)"
$childCount = @($childProcs).Count

$idleProc.Refresh()
$cpuStart = $idleProc.TotalProcessorTime.TotalMilliseconds
$wsStartMb = [Math]::Round($idleProc.WorkingSet64 / 1MB, 2)
$privStartMb = [Math]::Round($idleProc.PrivateMemorySize64 / 1MB, 2)

Start-Sleep -Seconds $IdleSampleSeconds

$idleProc.Refresh()
$cpuEnd = $idleProc.TotalProcessorTime.TotalMilliseconds
$wsEndMb = [Math]::Round($idleProc.WorkingSet64 / 1MB, 2)
$privEndMb = [Math]::Round($idleProc.PrivateMemorySize64 / 1MB, 2)

$cpuDeltaMs = $cpuEnd - $cpuStart
$idleCpuPct = [Math]::Round(($cpuDeltaMs / ($IdleSampleSeconds * 1000.0 * $cpu.NumberOfLogicalProcessors)) * 100.0, 3)

Write-Output ("Notes Loaded: {0} | Child Processes: {1}" -f $noteCount, $childCount)
Write-Output ("Resident Working Set (docked idle): {0} MB -> {1} MB  [Target <= 100 MB]" -f $wsStartMb, $wsEndMb)
Write-Output ("Private Memory (docked idle):       {0} MB -> {1} MB" -f $privStartMb, $privEndMb)
Write-Output ("Idle CPU ({0}s avg):                 {1}%  [Target <= 0.5%]" -f $IdleSampleSeconds, $idleCpuPct)

if (-not $idleProc.HasExited) {
    Stop-Process -Id $idleProc.Id -Force
}
Remove-Item -Recurse -Force $benchWorkspace -ErrorAction SilentlyContinue
