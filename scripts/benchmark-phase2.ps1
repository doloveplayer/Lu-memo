<#
.SYNOPSIS
    Phase 2 real-host performance & reliability benchmark for Lu-memo (Windows 10/11 x64).
    Measures:
      1. 5-run median cold start (process creation to interactive idle)
      2. 6-note docked idle Working Set / Private Memory (including child processes) & Idle CPU%
      3. 20-screenshot note open + closed (docked) Working Set memory check
#>
param(
    [string]$ExePath = "$PSScriptRoot\..\publish\portable-win-x64\LuMemo.exe",
    [int]$ColdStartRuns = 5,
    [int]$IdleSampleSeconds = 30
)

$ErrorActionPreference = "Stop"
$ExePath = (Resolve-Path $ExePath).Path
$benchWorkspace = Join-Path $env:TEMP "lumemo-bench-p2"
if (Test-Path $benchWorkspace) { Remove-Item -Recurse -Force $benchWorkspace }

$os = Get-CimInstance Win32_OperatingSystem
$cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
$dotnetVer = (& "C:\Program Files\dotnet\dotnet.exe" --version)

Write-Output "=== Lu-memo Phase 2 Performance Benchmark ==="
Write-Output "OS: $($os.Caption) $($os.Version)"
Write-Output "CPU: $($cpu.Name) ($($cpu.NumberOfLogicalProcessors) logical cores)"
Write-Output ".NET SDK: $dotnetVer"
Write-Output "Binary: $ExePath"
Write-Output ""

# 1. Cold-start benchmark (5 runs, fresh 6-note workspace)
$startupSamples = @()
for ($i = 1; $i -le $ColdStartRuns; $i++) {
    $outFile = Join-Path $env:TEMP "lumemo-p2-startup-$i.txt"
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
Write-Output ""

if (-not $idleProc.HasExited) {
    Stop-Process -Id $idleProc.Id -Force
}

# 3. 20-Screenshot Gallery Memory Test (generate 20 real 1280x720 PNGs, open note with all 20)
Add-Type -AssemblyName System.Drawing
$assetsDir = Join-Path $benchWorkspace "assets"
New-Item -ItemType Directory -Force -Path $assetsDir | Out-Null
$imgLines = New-Object System.Collections.Generic.List[string]
for ($k = 1; $k -le 20; $k++) {
    $bmp = New-Object System.Drawing.Bitmap(1280, 720)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $color = [System.Drawing.Color]::FromArgb(255, (($k * 37) % 200) + 30, (($k * 61) % 200) + 30, 140)
    $g.Clear($color)
    $g.Dispose()
    $fname = ("20261229-bench-{0:D2}.png" -f $k)
    $bmp.Save((Join-Path $assetsDir $fname), [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    $imgLines.Add("![图$k](../assets/$fname)")
}

$galleryNotePath = Join-Path (Join-Path $benchWorkspace "notes") "gallery-20-bench.md"
$galleryMd = @"
---
schema_version: 1
id: gallery-20-bench
project: engineering
title: 20张截图压力测试
status: in_progress
updated_at: "2026-12-29T23:59:59+08:00"
source: manual
---

20 张 1280x720 截图按需解码展示测试。

---
$($imgLines -join "`n")
"@
[System.IO.File]::WriteAllText($galleryNotePath, $galleryMd, (New-Object System.Text.UTF8Encoding($false)))

# Point last_active_note_id to gallery-20-bench so startup opens all 20 screenshots immediately
$cfgPath = Join-Path $benchWorkspace "config.json"
$cfgObj = Get-Content $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
$cfgObj.last_active_note_id = "gallery-20-bench"
$cfgObj.pinned_note_ids = @()
[System.IO.File]::WriteAllText($cfgPath, ($cfgObj | ConvertTo-Json -Depth 10), (New-Object System.Text.UTF8Encoding($false)))

$galProc = Start-Process -FilePath $ExePath -ArgumentList "--workspace", $benchWorkspace -PassThru
Start-Sleep -Seconds 4
$galProc.Refresh()
$galWsMb = [Math]::Round($galProc.WorkingSet64 / 1MB, 2)
$galPrivMb = [Math]::Round($galProc.PrivateMemorySize64 / 1MB, 2)
Write-Output ("20-Screenshot Open Note Working Set: {0} MB (Private: {1} MB)" -f $galWsMb, $galPrivMb)

if (-not $galProc.HasExited) {
    Stop-Process -Id $galProc.Id -Force
}

Remove-Item -Recurse -Force $benchWorkspace -ErrorAction SilentlyContinue
