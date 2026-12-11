# Runs the in-game self-test (baseline starts vanilla directly; other modes use -quicktest),
# waits for "[OWTEST] DONE", then prints the [OWTEST] lines and any errors. Your mod list is backed up and restored.
#
#   powershell -ExecutionPolicy Bypass -File Tools\selftest.ps1 -Mode chunks -OutDir maintenance\2026-12-09\m1-snapshots\run
#
# Modes: baseline (vanilla map with shared FPS, TPS, memory and save/load probe),
#        loader (loader anchors, groupless windows, ticking, perf, save/load, travel and closing),
#        fidelity (climate follows travel/walking, landmark mutators, snapshots and save/load),
#        travel (destinations, settlement discovery, whole-group relocation, snapshots, save/load, merge and world overlay),
#        ui (world fast travel, colonist and base markers, stored base and window minimap),
#        windows (split, ownership handovers, two-window recycle/save/load, merge, twins and perf),
#        chunks (four-direction recycling, exact snapshots, straggler rule, save/load and perf),
#        seam (neighbour systems on x/z seams, pathing/rooms/walking on x/z/corner, corner drawing FPS),
#        player (caravan/edge-exit controls absent; follow camera across x/z seams and toggle off),
#        catchup (ten-day stored-chunk growth, rot, deterioration, fuel, batteries, age and temperature),
#        away (stored outpost raids, reports, controls and deterministic outcomes),
#        droppods (real non-quick start: colonists fall in pods; the start window must stay open),
#        recycle (six forced recycles in place: fast perf check of the 1 s recycle budget),
#        gen (our 750x750 start window: tile lookup, biomes, determinism, continuity, poles, wrap walls, idle perf).
#   powershell -ExecutionPolicy Bypass -File Tools\selftest.ps1 -Mode gen -OutDir maintenance\2026-12-09\m1-gen\run
# -Biome <BiomeDef> (default TemperateForest) and -Seed (default openworld) make perf runs comparable.
# Build first: dotnet build -c Release in Source\ (or Baseline\ for baseline); each deploys its mod.
param(
    [Parameter(Mandatory = $true)][string]$Mode,
    [int]$Size = 750,
    [string]$OutDir = "",
    [int]$TimeoutSeconds = 1200,
    [string]$Biome = "TemperateForest",
    [string]$Seed = "openworld"
)

function ConvertFrom-PerfSummary([string]$Line) {
    $values = @{}
    foreach ($match in [regex]::Matches($Line, '(\w+)=([^\s]+)')) {
        $values[$match.Groups[1].Value] = $match.Groups[2].Value
    }
    return $values
}

function Compare-PerfSummary([string]$Line, [string]$BaselineLine) {
    $current = ConvertFrom-PerfSummary $Line
    $baseline = ConvertFrom-PerfSummary $BaselineLine
    $culture = [System.Globalization.CultureInfo]::InvariantCulture
    foreach ($key in @('biome', 'seed', 'size')) {
        if ($current[$key] -ne $baseline[$key]) { throw "Baseline $key is $($baseline[$key]) but this run's is $($current[$key]); not comparable." }
    }
    foreach ($key in @('fps', 'worstFrameMs', 'runWorstFrameMs', 'tps', 'msPerTick',
                       'gcMB', 'privateMB', 'workingSetMB', 'saveMB', 'saveS', 'loadS')) {
        if (-not $current.ContainsKey($key) -or -not $baseline.ContainsKey($key)) {
            throw "Missing perf summary metric: $key"
        }
        $value = [double]::Parse($current[$key], $culture)
        $reference = [double]::Parse($baseline[$key], $culture)
        $ratio = if ($reference -eq 0) { 'n/a' } else { ($value / $reference).ToString('F2', $culture) }
        "[OWTEST] perf vs baseline ${key}: $($current[$key]) vs $($baseline[$key]) (x$ratio)"
    }
    if (-not $current.ContainsKey('hitchWorstFrameMs')) { throw 'Missing perf summary metric: hitchWorstFrameMs' }
    $hitch = [double]::Parse($current['hitchWorstFrameMs'], $culture)
    $budget = [double]::Parse($baseline['runWorstFrameMs'], $culture)
    $result = if ($hitch -le $budget) { 'PASS' } else { 'FAIL' }
    "[OWTEST] perf hitch budget: hitchWorstFrameMs $($current['hitchWorstFrameMs']) vs vanilla runWorstFrameMs $($baseline['runWorstFrameMs']) ($result)"
}

$ErrorActionPreference = "Stop"
$game = "C:\Program Files (x86)\Steam\steamapps\common\RimWorld"
$data = Join-Path $env:USERPROFILE "AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios"
$modsConfig = Join-Path $data "Config\ModsConfig.xml"
$log = Join-Path $data "Player.log"
if (-not (Test-Path $log)) { $log = Join-Path $data "Logs\Player.log" }
$shots = Join-Path $data "Screenshots"

if (Get-Process -Name RimWorld -ErrorAction SilentlyContinue) {
    throw "RimWorld is already running; close it first."
}

$backup = "$modsConfig.owtest-backup"
Copy-Item $modsConfig $backup -Force
$started = Get-Date
try {
    [xml]$cfg = Get-Content $modsConfig -Raw
    $active = $cfg.ModsConfigData.activeMods
    $wanted = @("ludeon.rimworld", "ludeon.rimworld.royalty", "ludeon.rimworld.ideology",
                "ludeon.rimworld.biotech", "ludeon.rimworld.anomaly", "ludeon.rimworld.odyssey")
    if ($Mode -eq 'baseline') { $wanted += 'matt.openworld.baseline' }
    else { $wanted = @('brrainz.harmony') + $wanted + @('matt.openworld') }
    $active.RemoveAll()
    foreach ($id in $wanted) { $li = $cfg.CreateElement("li"); $li.InnerText = $id; [void]$active.AppendChild($li) }
    $cfg.Save($modsConfig)

    $gameArgs = @("-openWorldSelfTest=$Mode", "-openWorldSize=$Size", "-openWorldSeed=$Seed")
    if ($Mode -eq 'baseline') { $gameArgs += '-openWorldBaseline' }
    else { $gameArgs += '-quicktest' }
    if ($Biome) { $gameArgs += "-openWorldBiome=$Biome" }
    if ($env:OW_EXTRA_ARGS) { $gameArgs += $env:OW_EXTRA_ARGS -split ' ' } # e.g. -openWorldLeakScan
    $p = Start-Process -FilePath (Join-Path $game "RimWorld.exe") -ArgumentList $gameArgs -PassThru -WindowStyle Hidden
    $done = $false
    while (((Get-Date) - $started).TotalSeconds -lt $TimeoutSeconds) {
        Start-Sleep -Seconds 3
        if ((Test-Path $log) -and (Get-Item $log).LastWriteTime -gt $started) {
            if (Select-String -Path $log -Pattern "\[OWTEST\] DONE" -Quiet) { $done = $true; break }
        }
        if ($p.HasExited) { break }
    }
    Start-Sleep -Seconds 5
    if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
}
finally {
    Copy-Item $backup $modsConfig -Force
    Remove-Item $backup -Force
}

Write-Output "---- result (done=$done) ----"
Select-String -Path $log -Pattern "\[OWTEST\]" | ForEach-Object { $_.Line }
Write-Output "---- errors in log ----"
Select-String -Path $log -Pattern " ERROR |Exception" -Context 0, 6 | Select-Object -First 20 | ForEach-Object { $_.Line; $_.Context.PostContext }

$comparison = @()
$summary = Select-String -Path $log -Pattern '\[OWTEST\] perf summary ' | Select-Object -Last 1
$baselineFile = Join-Path $PSScriptRoot "perf-baseline-$Biome.txt"
$clean = $done -and (Get-Item $log).LastWriteTime -gt $started -and
    (Select-String -Path $log -Pattern '\[OWTEST\] DONE .*failed=0 errors=0' -Quiet)
if ($summary) {
    if ($Mode -eq 'baseline') {
        if ($clean) { Set-Content -Path $baselineFile -Value $summary.Line -Encoding UTF8 }
        else { Write-Output "[OWTEST] baseline run not clean; $baselineFile left unchanged" }
    }
    elseif (Test-Path $baselineFile) {
        $comparison = @(Compare-PerfSummary $summary.Line (Get-Content $baselineFile -Raw))
        $comparison | Write-Output
        if ($comparison[-1] -match '\(FAIL\)$') {
            $clean = $false
            Write-Output '[OWTEST] FAIL perf hitch budget exceeded vanilla runWorstFrameMs'
        }
    }
}

if ($OutDir) {
    New-Item -ItemType Directory -Force $OutDir | Out-Null
    Copy-Item $log (Join-Path $OutDir "Player-$Mode-$Size.log") -Force
    if ($comparison.Count) { $comparison | Set-Content (Join-Path $OutDir 'perf-vs-baseline.txt') -Encoding UTF8 }
    Get-ChildItem $shots -Filter "owtest_*.png" -ErrorAction SilentlyContinue |
        Where-Object { $_.LastWriteTime -gt $started } |
        ForEach-Object { Move-Item $_.FullName (Join-Path $OutDir $_.Name) -Force }
}

Write-Output "[OWTEST] script summary mode=$Mode clean=$clean"
if (-not $clean) { exit 1 }
