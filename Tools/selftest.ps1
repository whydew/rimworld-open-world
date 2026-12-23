# Runs the in-game self-test in isolated per-mode data folders (never modifies your real ModsConfig.xml),
# waits for "[OWTEST] DONE", checks each mode's log for errors, and prints a summary table.
#
#   powershell -ExecutionPolicy Bypass -File Tools\selftest.ps1 -Modes recycle,seam,player,gen -Parallel 4
#   powershell -ExecutionPolicy Bypass -File Tools\selftest.ps1 -Mode chunks -OutDir maintenance\2026-12-09\m1-snapshots\run
#   powershell -ExecutionPolicy Bypass -File Tools\selftest.ps1 -Mode gen -Perf
#
# Modes: baseline (vanilla map with shared FPS, TPS, memory and save/load probe),
#        expedition (visible 100% planet, 20 miners and three traveling pairs, see docs/expedition-benchmark.md;
#                    -Hidden runs it without a window, for GC and memory checks only),
#        exitreplay (replay 30000 ticks of a save with a player alpaca, -FixtureSave <path.rws>),
#        walkreplay (return across a stored gap and regenerate two shrines, -NoPerf -FixtureSave <base4 Autosave-2.rws>),
#        autosave (replay an Open World save with -FixtureSave <path.rws> in isolated data),
#        commitment (two single-slot autosaves, anchored ship casket and stored Royalty shuttle),
#        legacysave (generate and reload an Open World save without a format marker),
#        vanillasave (load a colony saved without Open World, -FixtureSave <path.rws>: "needs a new game" message, file unchanged),
#        soak (hidden 1.0 gate: one quadrum with the storyteller on, in six cycles of walk, split/merge, raid, play and save/load;
#              about 1 h, timeout 4 h),
#        loader (loader anchors, groupless windows, ticking, perf, save/load, travel and closing),
#        handoverdefeat (split, merge and relocate the last colonist, then verify game over after death),
#        mechonly (mech-only colony: colony mechs hold and move the window once no human is left),
#        fidelity (climate follows travel/walking, landmark mutators, snapshots and save/load),
#        travel (destinations, settlement discovery, whole-group relocation, snapshots, save/load, merge and world overlay),
#        defeat (hostile base defenders kited then killed, chunk stored and reloaded: vanilla defeat letter, settlement and destination removed),
#        ui (world fast travel, colonist and base markers, stored base and window minimap),
#        windows (split, ownership handovers, two-window recycle/save/load, merge, twins and perf),
#        chunks (four-direction recycling, exact snapshots, straggler rule, save/load and perf),
#        seam (neighbour systems on x/z seams, pathing/rooms/walking on x/z/corner, corner drawing FPS),
#        player (caravan/edge-exit controls absent; follow camera across x/z seams and toggle off),
#        psvehicle (Perspective Shift driving of every Vanilla Vehicles Expanded land vehicle across x/z seams; needs Vehicle Framework and VVE),
#        catchup (ten-day stored-chunk growth, rot, deterioration, fuel, batteries, age and temperature),
#        away (stored outpost raids, reports, controls and deterministic outcomes),
#        droppods (real non-quick start: colonists fall in pods; the start window must stay open),
#        gravship (Odyssey "The Gravship" start stays at the orbital relay; landings from orbit and from a window enter the open world),
#        endgame (construct a ship, fire scheduled reactor startup raids and launch to victory credits),
#        pocket (whole group enters a pit gate / ancient hatch pocket map: window stays open, save/load, exit, travel away and back keeps the pocket map),
#        flood (Odyssey torrential-rain flood: void centre slot, no spread into void, stays on its map across unloads),
#        recycle (12 forced recycles, timing through clean meshes and replaying mesh work on fresh strips),
#        stream (walk east at ultrafast, checking six strips against the original two-chunk trigger),
#        vehicles (Vehicle Framework grids and reachability around six recycles; needs -ExtraMods with
#                  Vehicle Framework, Vanilla Vehicles Expanded and VFE Core in the game's Mods folder),
#        vehicleorders (Vehicle Framework move orders across the x, z and corner map edges, refused when walled in, never over
#                  the wrap edge; needs the same mods as vehicles),
#        mappreview (Map Preview opens no vanilla preview of a surface tile; needs -ExtraMods unlimitedhugs.hugslib,m00nl1ght.mappreview),
#        edgebuild (optional no-build border removal: off/on, seam room, wrap-edge footprints, pending slots, recycle, relocation,
#                   settings file, save/load, raid and visitor arrivals, simulated border-removal mods),
#        features (steam geysers, ruins and ancient dangers in start and explored chunks; determinism, snapshots, save/load),
#        gen (our 750x750 start window: tile lookup, biomes, determinism, continuity, poles, wrap walls, idle perf).
# -Modes defaults to -NoPerf (skips PerfProbe.Summary and baseline comparison); pass -Perf to run perf sequentially (-Parallel 1).
# -Parallel defaults to min(modes, floor(freeRAM_GB / 8)), at least 1.
# -Size defaults to 550 for -NoPerf runs (the default window) and 750 for perf runs (comparable with the baseline file).
# -CoreOnly runs without any DLC (players without Odyssey have no World.landmarks, for example).
# -ExtraMods <packageid,...> (lowercase) loads more mods (already in the Mods folder) between the DLC and Open World, for compatibility repros.
# -Biome <BiomeDef> (default TemperateForest) and -Seed (default openworld) make perf runs comparable.
# Build first: dotnet build -c Release in Source\ (or Baseline\ for baseline); each deploys its mod.
param(
    [string]$Mode = "",
    [string[]]$Modes = @(),
    [int]$Parallel = 0,
    [switch]$NoPerf,
    [switch]$Perf,
    [int]$Size = 0,
    [string]$OutDir = "",
    [int]$TimeoutSeconds = 1200,
    [string]$Biome = "TemperateForest",
    [string]$Seed = "openworld",
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\RimWorld",
    [switch]$Visible,
    [switch]$Hidden,
    [switch]$NormalProbe,
    [switch]$FullWorld,
    [string]$FixtureSave,
    [switch]$CoreOnly,
    [ValidateSet("royalty","ideology","biotech","anomaly","odyssey")][string]$DlcOnly,
    [string[]]$ExtraMods = @(),
    [string]$CompareTo = ""
)

# Functional runs use the default 550x550 window (11 chunks, the mod's default setting); perf runs and baseline
# use 750x750 so they stay comparable with Tools\perf-baseline-<Biome>.txt.
if ($Size -eq 0) { $Size = if ($NoPerf.IsPresent -or ($Modes.Count -gt 0 -and -not $Perf.IsPresent)) { 550 } else { 750 } }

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

function Write-ModsConfig([string]$Path, [string]$ModeName, [string]$Version) {
    $dlc = @("ludeon.rimworld.royalty", "ludeon.rimworld.ideology", "ludeon.rimworld.biotech",
             "ludeon.rimworld.anomaly", "ludeon.rimworld.odyssey")
    if ($CoreOnly -and $DlcOnly) { throw "Choose either CoreOnly or DlcOnly" }
    $wanted = @("ludeon.rimworld")
    if ($DlcOnly) { $wanted += "ludeon.rimworld.$DlcOnly" }
    elseif (!$CoreOnly) { $wanted += $dlc }
    if ($ModeName -eq 'baseline') { $wanted += 'matt.openworld.baseline' }
    else { $wanted = @('brrainz.harmony') + $wanted + @($ExtraMods | ForEach-Object { $_ -split ',' } | Where-Object { $_ }) + @('matt.openworld') }
    $items = ($wanted | ForEach-Object { "    <li>$_</li>" }) -join "`n"
    # Listed as known, an inactive DLC stays off; otherwise the game enables it as newly installed.
    $known = ($dlc | ForEach-Object { "    <li>$_</li>" }) -join "`n"
    $xml = @"
<?xml version="1.0" encoding="utf-8"?>
<ModsConfigData>
  <version>$Version</version>
  <activeMods>
$items
  </activeMods>
  <knownExpansions>
$known
  </knownExpansions>
</ModsConfigData>
"@
    Set-Content -Path $Path -Value $xml -Encoding UTF8
}

$ErrorActionPreference = "Stop"
$modeList = @()
if ($Modes.Count -gt 0) {
    $modeList = @($Modes | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
} elseif ($Mode) {
    $modeList = @($Mode.Trim())
} else {
    throw "Specify -Mode <mode> or -Modes <m1,m2,...>."
}

$useNoPerf = $NoPerf.IsPresent -or ($Modes.Count -gt 0 -and -not $Perf.IsPresent)
$fixtureMode = @('autosave', 'vanillasave', 'exitreplay', 'walkreplay') | Where-Object { $modeList -contains $_ } | Select-Object -First 1
if ($fixtureMode) {
    if ($modeList.Count -ne 1 -or !$FixtureSave -or !(Test-Path -LiteralPath $FixtureSave -PathType Leaf)) {
        throw "Run $fixtureMode alone with -FixtureSave <path.rws>"
    }
    $useNoPerf = $true
    if (!$PSBoundParameters.ContainsKey('Size')) { $Size = 550 }
}
if ($modeList -contains 'soak' -or $modeList -contains 'year') {
    if (!$PSBoundParameters.ContainsKey('Size')) { $Size = 550 }
    if (!$PSBoundParameters.ContainsKey('TimeoutSeconds')) { $TimeoutSeconds = if ($modeList -contains "year") { 57600 } else { 14400 } }
}
if ($modeList -contains 'expedition') {
    if ($Hidden -and $CompareTo) { throw "Hidden expeditions cannot use -CompareTo" }
    if ($Hidden -and $Visible) { throw "Choose either -Visible or -Hidden" }
    if ($CompareTo) {
        . (Join-Path $PSScriptRoot 'expedition-visibility.ps1')
        Assert-VisibleExpedition $CompareTo
    }
    if ($modeList.Count -ne 1 -or $NoPerf) { throw "Run expedition alone with performance logging enabled" }
    if (!$PSBoundParameters.ContainsKey('Size')) { $Size = 550 }
    $Biome = 'TropicalRainforest'
    $useNoPerf = $false
    $Parallel = 1
}
if ($Perf.IsPresent) {
    $useNoPerf = $false
    $Parallel = 1
}

if ($Parallel -le 0) {
    $freeGB = ((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory) / 1MB
    $Parallel = [Math]::Max(1, [Math]::Min($modeList.Count, [int][Math]::Floor($freeGB / 8.0)))
}

$game = $GameDir
$exe = Join-Path $game "RimWorld.exe"
$userData = Join-Path $env:USERPROFILE "AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios"
$userConfig = Join-Path $userData "Config"
$userPrefs = Join-Path $userConfig "Prefs.xml"
$userModsConfig = Join-Path $userConfig "ModsConfig.xml"
$sharedLog = Join-Path $userData "Logs\Player.log"
if (-not (Test-Path $sharedLog)) { $sharedLog = Join-Path $userData "Player.log" }

$rimVersion = "1.7.5005 rev1326"
if (Test-Path $userModsConfig) {
    try {
        [xml]$ucfg = Get-Content $userModsConfig -Raw
        if ($ucfg.ModsConfigData.version) { $rimVersion = $ucfg.ModsConfigData.version }
    } catch { }
}

$runStamp = Get-Date -Format "yyyy-MM-dd"
$runName = "run-$(Get-Date -Format 'HHmmss')"
$runRoot = if ($OutDir) { $OutDir } else { Join-Path "maintenance" (Join-Path $runStamp $runName) }
New-Item -ItemType Directory -Force $runRoot | Out-Null
$runRootAbs = (Resolve-Path $runRoot).Path
if ($modeList -contains 'expedition') {
    if (Test-Path (Join-Path $runRootAbs 'expedition/Player-expedition-*.log')) {
        throw "Choose a new -OutDir to preserve the previous expedition run"
    }
    $visibility = if ($Hidden) { 'hidden' } else { 'visible' }
    Set-Content -LiteralPath (Join-Path $runRootAbs 'visibility.txt') -Value $visibility
    $assembly = Join-Path $game 'Mods/OpenWorld/Assemblies/OpenWorld.dll'
    (Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash | Set-Content (Join-Path $runRootAbs 'build.sha256')
}

$suiteStarted = Get-Date
$queue = [System.Collections.Generic.Queue[string]]::new()
foreach ($m in $modeList) { $queue.Enqueue($m) }
$running = [System.Collections.Generic.List[hashtable]]::new()
$completed = [System.Collections.Generic.List[hashtable]]::new()

Write-Output "[OWTEST] suite modes=$($modeList -join ',') parallel=$Parallel noPerf=$useNoPerf out=$runRootAbs"

try {
    while ($queue.Count -gt 0 -or $running.Count -gt 0) {
        while ($queue.Count -gt 0 -and $running.Count -lt $Parallel) {
            $nextMode = $queue.Peek()
            if ($nextMode -eq 'baseline' -and $running.Count -gt 0) { break }
            if ($running | Where-Object { $_.Mode -eq 'baseline' }) { break }
            $null = $queue.Dequeue()

            $modeDir = Join-Path $runRootAbs $nextMode
            $dataDir = Join-Path $modeDir "data"
            $cfgDir = Join-Path $dataDir "Config"
            New-Item -ItemType Directory -Force $cfgDir | Out-Null
            if ($nextMode -eq $fixtureMode) {
                $saves = Join-Path $dataDir 'Saves'
                if (Test-Path -LiteralPath $saves) { throw "Choose a fresh $fixtureMode -OutDir" }
                New-Item -ItemType Directory -Path $saves | Out-Null
                Copy-Item -LiteralPath $FixtureSave -Destination (Join-Path $saves 'OpenWorldFixture.rws')
                (Get-FileHash -LiteralPath $FixtureSave).Hash | Set-Content (Join-Path $modeDir 'fixture.sha256')
            }
            if (Test-Path $userPrefs) { Copy-Item $userPrefs (Join-Path $cfgDir "Prefs.xml") -Force }
            if ($nextMode -eq "expedition" -and (Test-Path $userPrefs)) {
                $prefsPath = Join-Path $cfgDir "Prefs.xml"
                [xml]$prefs = Get-Content $prefsPath -Raw
                $prefs.DocumentElement.fullscreen = "False"
                $prefs.DocumentElement.screenWidth = "1280"
                $prefs.DocumentElement.screenHeight = "800"
                $prefs.Save($prefsPath)
            }
            Write-ModsConfig -Path (Join-Path $cfgDir "ModsConfig.xml") -ModeName $nextMode -Version $rimVersion

            Copy-Item (Join-Path $cfgDir "ModsConfig.xml") (Join-Path $modeDir "requested.xml")
            $logPath = Join-Path $modeDir "Player-$nextMode-$Size.log"
            $gameArgs = @(
                "-savedatafolder=$dataDir",
                "-openWorldSelfTest=$nextMode",
                "-openWorldSize=$Size",
                "-openWorldSeed=$Seed"
            )
            if ($nextMode -eq 'baseline') {
                $gameArgs += '-openWorldBaseline'
            } else {
                if ($NormalProbe -and $nextMode -eq 'expedition') { $gameArgs += '-openWorldNormalProbe' }
                # Multiplayer joiners start at the main menu; the host learns how many players to wait for.
                if ($nextMode -notin @('mpclient', 'mplate', 'mfclient', 'mpwatch')) { $gameArgs += '-quicktest' }
                if ($nextMode -match '^m[pf]') { $gameArgs += "-openWorldMpPlayers=$(@($modeList | Where-Object { $_ -match '^m[pf]' }).Count)" }
                $gameArgs += "-openWorldLog=$logPath"
                if ($useNoPerf) { $gameArgs += '-openWorldNoPerf' }
            }
            if ($FullWorld) { $gameArgs += "-openWorldCoverage=1" }
            if ($Biome) { $gameArgs += "-openWorldBiome=$Biome" }
            if ($env:OW_EXTRA_ARGS) { $gameArgs += $env:OW_EXTRA_ARGS -split ' ' }

            $started = Get-Date
            $proc = Start-Process -FilePath $exe -ArgumentList $gameArgs -PassThru -WindowStyle $(if ($Visible -or ($nextMode -eq "expedition" -and -not $Hidden)) { "Normal" } else { "Hidden" })
            Write-Output "[OWTEST] launched mode=$nextMode pid=$($proc.Id)"
            $running.Add(@{
                Mode      = $nextMode
                Process   = $proc
                ModeDir   = $modeDir
                DataDir   = $dataDir
                LogPath   = $logPath
                Started   = $started
                Done      = $false
                TimedOut  = $false
            })
        }

        if ($running.Count -eq 0) { continue }
        Start-Sleep -Seconds 1

        for ($i = $running.Count - 1; $i -ge 0; $i--) {
            $inst = $running[$i]
            $checkLog = if ($inst.Mode -eq 'baseline') { $sharedLog } else { $inst.LogPath }
            $done = $false
            if ((Test-Path $checkLog) -and (Get-Item $checkLog).LastWriteTime -gt $inst.Started) {
                if (Select-String -Path $checkLog -Pattern '\[OWTEST\] DONE' -Quiet) {
                    $done = $true
                }
            }
            $timedOut = ((Get-Date) - $inst.Started).TotalSeconds -ge $TimeoutSeconds
            if ($done -or $inst.Process.HasExited -or $timedOut) {
                $inst.Done = $done
                $inst.TimedOut = $timedOut -and -not $done
                if ($done) {
                    $waitEnd = (Get-Date).AddSeconds(3)
                    while (-not $inst.Process.HasExited -and (Get-Date) -lt $waitEnd) {
                        Start-Sleep -Milliseconds 200
                    }
                }
                if (-not $inst.Process.HasExited) {
                    Stop-Process -Id $inst.Process.Id -Force -ErrorAction SilentlyContinue
                }
                $inst.Ended = Get-Date
                if ($inst.Mode -eq 'baseline' -and (Test-Path $sharedLog)) {
                    Copy-Item $sharedLog $inst.LogPath -Force
                }
                $running.RemoveAt($i)
                $completed.Add($inst)
                $secs = [Math]::Round(($inst.Ended - $inst.Started).TotalSeconds, 1)
                Write-Output "[OWTEST] finished mode=$($inst.Mode) done=$done timedOut=$($inst.TimedOut) seconds=$secs"
            }
        }
    }
}
finally {
    foreach ($inst in $running) {
        if ($inst.Process -and -not $inst.Process.HasExited) {
            Stop-Process -Id $inst.Process.Id -Force -ErrorAction SilentlyContinue
        }
    }
}

$results = [System.Collections.Generic.List[psobject]]::new()
$allClean = $true

foreach ($m in $modeList) {
    $inst = $completed | Where-Object { $_.Mode -eq $m } | Select-Object -First 1
    $logPath = $inst.LogPath
    $seconds = [Math]::Round(($inst.Ended - $inst.Started).TotalSeconds, 1)

    Write-Output ""
    Write-Output "==== $m (done=$($inst.Done), ${seconds}s) ===="
    if (Test-Path $logPath) {
        Select-String -Path $logPath -Pattern '\[OWTEST\]' | ForEach-Object { $_.Line }
        # Multiplayer's server throws while refusing a client that connects before the host is ready; the client retries.
        $errMatches = @(Select-String -Path $logPath -Pattern ' ERROR |Exception' -Context 0, 6 |
            Where-Object { $_.Line -notmatch 'MpServerLog: Exception ticking the server: System\.NullReferenceException' -or
                ($_.Context.PostContext -join "`n") -notmatch 'ServerDisconnectPacket\.Bind' })
        if ($errMatches.Count -gt 0) {
            Write-Output "---- errors in log ($($errMatches.Count)) ----"
            $errMatches | Select-Object -First 20 | ForEach-Object { $_.Line; $_.Context.PostContext }
        }
    } else {
        Write-Output "[OWTEST] missing log: $logPath"
        $errMatches = @()
    }

    $passed = 0; $failed = 0; $errors = 0
    $doneMatch = if (Test-Path $logPath) { Select-String -Path $logPath -Pattern '\[OWTEST\] DONE .*passed=(\d+) failed=(\d+) errors=(\d+)' | Select-Object -Last 1 } else { $null }
    if ($doneMatch) {
        $passed = [int]$doneMatch.Matches[0].Groups[1].Value
        $failed = [int]$doneMatch.Matches[0].Groups[2].Value
        $errors = [int]$doneMatch.Matches[0].Groups[3].Value
    }

    $clean = $inst.Done -and ($null -ne $doneMatch) -and ($failed -eq 0) -and ($errors -eq 0) -and ($errMatches.Count -eq 0)

    if (-not $useNoPerf -and (Test-Path $logPath)) {
        $summary = Select-String -Path $logPath -Pattern '\[OWTEST\] perf summary ' | Select-Object -Last 1
        $baselineFile = Join-Path $PSScriptRoot "perf-baseline-$Biome.txt"
        if ($summary) {
            if ($m -eq 'baseline') {
                if ($clean) { Set-Content -Path $baselineFile -Value $summary.Line -Encoding UTF8 }
                else { Write-Output "[OWTEST] baseline run not clean; $baselineFile left unchanged" }
            } elseif ($m -notin @('expedition', 'soak', 'year') -and (Test-Path $baselineFile)) {
                $comparison = @(Compare-PerfSummary $summary.Line (Get-Content $baselineFile -Raw))
                $comparison | Write-Output
                $comparison | Set-Content (Join-Path $inst.ModeDir 'perf-vs-baseline.txt') -Encoding UTF8
                if ($comparison[-1] -match '\(FAIL\)$') {
                    $clean = $false
                    Write-Output '[OWTEST] FAIL perf hitch budget exceeded vanilla runWorstFrameMs'
                }
            }
        }
    }

    $shotsDir = Join-Path $inst.DataDir "Screenshots"
    Get-ChildItem $shotsDir -Filter "owtest_*.png" -ErrorAction SilentlyContinue |
        ForEach-Object { Move-Item $_.FullName (Join-Path $inst.ModeDir $_.Name) -Force }

    if ($clean -and $m -eq 'expedition') {
        & (Join-Path $PSScriptRoot 'compare-expedition.ps1') -After $runRootAbs -Before $CompareTo
    }
    if (-not $clean) { $allClean = $false }
    $results.Add([pscustomobject]@{
        mode    = $m
        passed  = $passed
        failed  = $failed
        errors  = $errors
        seconds = $seconds
        clean   = $clean
    })
}

$totalSeconds = [Math]::Round(((Get-Date) - $suiteStarted).TotalSeconds, 1)
Write-Output ""
Write-Output "==== summary (wall=${totalSeconds}s) ===="
$results | Format-Table -AutoSize | Out-String | Write-Output
Write-Output "[OWTEST] script summary modes=$($modeList -join ',') wall=${totalSeconds}s clean=$allClean"
if (-not $allClean) { exit 1 }
