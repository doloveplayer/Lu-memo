<#
.SYNOPSIS
    Phase 3 full-scale performance & memory-dropback benchmark (closes Issue #5).
    Measures:
      1. 6-note baseline: 5-run cold start median, docked Working Set / Private RAM, Idle CPU%
      2. 100-note + 1000-todo scale: 5-run cold start median, docked Working Set / Private RAM, CLI search latency
      3. 20-screenshot gallery open -> closed (docked) memory dropback verification
#>
param(
    [string]$ExePath = "$PSScriptRoot\..\publish\portable-win-x64\LuMemo.exe",
    [string]$CliPath = "$PSScriptRoot\..\publish\portable-win-x64\lumemo-cli.exe",
    [int]$ColdStartRuns = 5,
    [int]$IdleSampleSeconds = 20
)

$ErrorActionPreference = "Stop"
$ExePath = (Resolve-Path $ExePath).Path
$CliPath = (Resolve-Path $CliPath).Path

$os = Get-CimInstance Win32_OperatingSystem
$cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
$dotnetVer = (& "C:\Program Files\dotnet\dotnet.exe" --version)

Write-Output "=== Lu-memo Phase 3 Scale & Memory-Dropback Benchmark ==="
Write-Output "OS: $($os.Caption) $($os.Version)"
Write-Output "CPU: $($cpu.Name) ($($cpu.NumberOfLogicalProcessors) logical cores)"
Write-Output ".NET SDK: $dotnetVer"
Write-Output "Desktop Binary: $ExePath"
Write-Output "CLI Binary:     $CliPath"
Write-Output ""

function Measure-ColdStart([string]$WorkspaceDir, [int]$Runs) {
    $samples = @()
    for ($i = 1; $i -le $Runs; $i++) {
        $outFile = Join-Path $env:TEMP "lumemo-p3-start-$i.txt"
        if (Test-Path $outFile) { Remove-Item $outFile -Force }
        $proc = Start-Process -FilePath $ExePath -ArgumentList "--workspace", $WorkspaceDir, "--benchmark-startup", "--benchmark-out", $outFile -PassThru
        $proc.WaitForExit(20000) | Out-Null
        if (Test-Path $outFile) {
            $raw = Get-Content $outFile -Raw
            if ($raw -match 'STARTUP_MS=(\d+)') { $samples += [int]$Matches[1] }
            Remove-Item $outFile -Force
        }
    }
    $sorted = $samples | Sort-Object
    $median = $sorted[[int]([Math]::Floor($sorted.Count / 2))]
    return [PSCustomObject]@{ Samples = ($samples -join ", "); MedianMs = $median }
}

# --- 1. 6-Note Baseline ---
$ws6 = Join-Path $env:TEMP "lumemo-bench-p3-6"
if (Test-Path $ws6) { Remove-Item -Recurse -Force $ws6 }
$start6 = Measure-ColdStart -WorkspaceDir $ws6 -Runs $ColdStartRuns
Write-Output ("1) 6-Note Cold Start Median ({0} runs): {1} ms  [{2}]  [Target <= 1500 ms]" -f $ColdStartRuns, $start6.MedianMs, $start6.Samples)

$p6 = Start-Process -FilePath $ExePath -ArgumentList "--workspace", $ws6, "--docked-only" -PassThru
Start-Sleep -Seconds 3
$p6.Refresh()
$cpu0 = $p6.TotalProcessorTime.TotalMilliseconds
$ws6Start = [Math]::Round($p6.WorkingSet64 / 1MB, 2)
$priv6Start = [Math]::Round($p6.PrivateMemorySize64 / 1MB, 2)
Start-Sleep -Seconds $IdleSampleSeconds
$p6.Refresh()
$cpu1 = $p6.TotalProcessorTime.TotalMilliseconds
$ws6End = [Math]::Round($p6.WorkingSet64 / 1MB, 2)
$priv6End = [Math]::Round($p6.PrivateMemorySize64 / 1MB, 2)
$idlePct = [Math]::Round((($cpu1 - $cpu0) / ($IdleSampleSeconds * 1000.0 * $cpu.NumberOfLogicalProcessors)) * 100.0, 3)
$children6 = @(Get-CimInstance Win32_Process -Filter "ParentProcessId = $($p6.Id)").Count
if (-not $p6.HasExited) { Stop-Process -Id $p6.Id -Force }
Write-Output ("   6-Note Docked RAM: WorkingSet {0} -> {1} MB, Private {2} -> {3} MB, Children={4}, Idle CPU ({5}s)={6}%" -f $ws6Start, $ws6End, $priv6Start, $priv6End, $children6, $IdleSampleSeconds, $idlePct)
Write-Output ""

# --- 2. 100-Note + 1000-Todo Scale Workspace (plus 50 expired recovery files to verify deferred startup prune!) ---
$ws100 = Join-Path $env:TEMP "lumemo-bench-p3-100"
if (Test-Path $ws100) { Remove-Item -Recurse -Force $ws100 }
New-Item -ItemType Directory -Force -Path (Join-Path $ws100 "notes"), (Join-Path $ws100 "assets"), (Join-Path $ws100 "archive"), (Join-Path $ws100 "recovery") | Out-Null

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
for ($i = 1; $i -le 100; $i++) {
    $proj = if ($i % 4 -eq 0) { "null" } elseif ($i % 3 -eq 0) { "engineering" } elseif ($i % 3 -eq 1) { "research" } else { "operations" }
    $todos = (1..10 | ForEach-Object { "- [ ] Scale Todo $i-$_" }) -join "`n"
    $md = @"
---
schema_version: 1
id: scale-note-$("{0:D3}" -f $i)
project: $proj
title: 大规模测试便笺 $i
status: in_progress
updated_at: "2026-12-29T10:00:00+08:00"
next_action: "推进阶段步骤 $i"
source: manual
---

第 $i 篇测试正文内容。

$todos
"@
    [System.IO.File]::WriteAllText((Join-Path (Join-Path $ws100 "notes") ("scale-note-{0:D3}.md" -f $i)), $md, $utf8NoBom)
}

# Plant 50 old recovery files to confirm startup stays fast with deferred pruning
for ($r = 1; $r -le 50; $r++) {
    $rf = Join-Path (Join-Path $ws100 "recovery") "stale-$r.md"
    [System.IO.File]::WriteAllText($rf, "stale backup $r", $utf8NoBom)
    [System.IO.File]::SetLastWriteTime($rf, (Get-Date).AddDays(-45))
}

$start100 = Measure-ColdStart -WorkspaceDir $ws100 -Runs $ColdStartRuns
Write-Output ("2) 100-Note + 1000-Todo Cold Start Median ({0} runs): {1} ms  [{2}]  [Target <= 1500 ms]" -f $ColdStartRuns, $start100.MedianMs, $start100.Samples)

$p100 = Start-Process -FilePath $ExePath -ArgumentList "--workspace", $ws100, "--docked-only" -PassThru
Start-Sleep -Seconds 4
$p100.Refresh()
$ws100Mb = [Math]::Round($p100.WorkingSet64 / 1MB, 2)
$priv100Mb = [Math]::Round($p100.PrivateMemorySize64 / 1MB, 2)
$remainingStale = (Get-ChildItem (Join-Path $ws100 "recovery") -Filter "stale-*.md").Count
if (-not $p100.HasExited) { Stop-Process -Id $p100.Id -Force }
Write-Output ("   100-Note Docked RAM: WorkingSet {0} MB, Private {1} MB | Deferred Stale Pruned: {2}/50 removed" -f $ws100Mb, $priv100Mb, (50 - $remainingStale))

$cliSw = [System.Diagnostics.Stopwatch]::StartNew()
$cliOut = & $CliPath search "步骤 57" --workspace $ws100 --compact
$cliSw.Stop()
$cliParsed = $cliOut | ConvertFrom-Json
Write-Output ("   CLI Search (100 notes / 1000 todos): {0} ms (matches={1}, ok={2})" -f $cliSw.ElapsedMilliseconds, $cliParsed.data.count, $cliParsed.ok)
Write-Output ""

# --- 3. 20-Screenshot Open -> Folded / Closed Memory Dropback ---
Add-Type -AssemblyName System.Drawing
$galDir = Join-Path (Join-Path $ws6 "notes") "草稿"
$assetsDir = Join-Path $galDir "assets"
New-Item -ItemType Directory -Force -Path $assetsDir | Out-Null
$imgLines = New-Object System.Collections.Generic.List[string]
for ($k = 1; $k -le 20; $k++) {
    $bmp = New-Object System.Drawing.Bitmap(1280, 720)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.Clear([System.Drawing.Color]::FromArgb(255, (($k * 37) % 200) + 30, (($k * 61) % 200) + 30, 140))
    $g.Dispose()
    $fname = ("20261229-p3-{0:D2}.png" -f $k)
    $bmp.Save((Join-Path $assetsDir $fname), [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    $imgLines.Add("![图$k](./assets/$fname)")
}
$galPath = Join-Path $galDir "gallery-20-p3.md"
$galMd = @"
---
schema_version: 1
id: gallery-20-p3
project: null
title: 20张截图异步图库压测
status: in_progress
updated_at: "2026-12-29T23:59:59+08:00"
source: manual
---

20 张 1280x720 截图流式异步解码与折叠回落测试。

---
$($imgLines -join "`n")
"@
[System.IO.File]::WriteAllText($galPath, $galMd, $utf8NoBom)

$cfgPath = Join-Path $ws6 "config.json"
$cfgObj = Get-Content $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
$cfgObj.last_active_note_id = "gallery-20-p3"
$cfgObj.pinned_note_ids = @()
[System.IO.File]::WriteAllText($cfgPath, ($cfgObj | ConvertTo-Json -Depth 10), $utf8NoBom)

$pGal = Start-Process -FilePath $ExePath -ArgumentList "--workspace", $ws6 -PassThru
Start-Sleep -Seconds 4
$pGal.Refresh()
$galOpenWs = [Math]::Round($pGal.WorkingSet64 / 1MB, 2)
$galOpenPriv = [Math]::Round($pGal.PrivateMemorySize64 / 1MB, 2)

# Close the 20-screenshot note IN THE SAME LIVE PROCESS (moving note to archive triggers watcher close -> UnloadGalleryBitmaps -> Deferred LOH GC)
Move-Item $galPath (Join-Path (Join-Path $ws6 "archive") "gallery-20-p3.md") -Force
Start-Sleep -Seconds 3
$pGal.Refresh()
$galDropWs = [Math]::Round($pGal.WorkingSet64 / 1MB, 2)
$galDropPriv = [Math]::Round($pGal.PrivateMemorySize64 / 1MB, 2)
if (-not $pGal.HasExited) { Stop-Process -Id $pGal.Id -Force }

# Restore note and test opening with images collapsed (Issue #1 folded thumbnail zero-decode check)
Move-Item (Join-Path (Join-Path $ws6 "archive") "gallery-20-p3.md") $galPath -Force
$cfgObj | Add-Member -NotePropertyName window_layouts -NotePropertyValue @{ "gallery-20-p3" = @{ is_images_collapsed = $true; is_folded = $false; width = 476; height = 560 } } -Force
[System.IO.File]::WriteAllText($cfgPath, ($cfgObj | ConvertTo-Json -Depth 10), $utf8NoBom)

$pCollapsed = Start-Process -FilePath $ExePath -ArgumentList "--workspace", $ws6 -PassThru
Start-Sleep -Seconds 3
$pCollapsed.Refresh()
$galColWs = [Math]::Round($pCollapsed.WorkingSet64 / 1MB, 2)
$galColPriv = [Math]::Round($pCollapsed.PrivateMemorySize64 / 1MB, 2)
if (-not $pCollapsed.HasExited) { Stop-Process -Id $pCollapsed.Id -Force }

Write-Output ("3) 20-Screenshot Gallery Expanded RAM:         WorkingSet {0} MB (Private: {1} MB)" -f $galOpenWs, $galOpenPriv)
Write-Output ("   20-Screenshot Closed -> Docked Dropback:    WorkingSet {0} MB (Private: {1} MB)  [Dropped {2} MB Private]" -f $galDropWs, $galDropPriv, [Math]::Round($galOpenPriv - $galDropPriv, 2))
Write-Output ("   20-Screenshot Images Collapsed RAM:         WorkingSet {0} MB (Private: {1} MB)  [Saved {2} MB Private]" -f $galColWs, $galColPriv, [Math]::Round($galOpenPriv - $galColPriv, 2))

Remove-Item -Recurse -Force $ws6, $ws100 -ErrorAction SilentlyContinue
