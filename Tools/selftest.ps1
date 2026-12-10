# Runs the in-game self-test: launches RimWorld with -quicktest -openWorldSelfTest=<mode> -openWorldSize=<n>,
# waits for "[OWTEST] DONE", then prints the [OWTEST] lines and any errors. Your mod list is backed up and restored.
#
#   powershell -ExecutionPolicy Bypass -File Tools\selftest.ps1 -Mode chunks -OutDir maintenance\2026-12-09\m1-snapshots\run
#
# Modes: loader (loader anchors, groupless windows, ticking, perf, save/load, travel and closing),
#        travel (destinations, settlement discovery, whole-group relocation, snapshots, save/load, merge and world overlay),
#        windows (split, ownership handovers, two-window recycle/save/load, merge, twins and perf),
#        chunks (four-direction recycling, exact snapshots, straggler rule, save/load and perf),
#        seam (neighbour systems on x/z seams, pathing/rooms/walking on x/z/corner, corner drawing FPS),
#        player (caravan/edge-exit controls absent; follow camera across x/z seams and toggle off),
#        catchup (ten-day stored-chunk growth, rot, deterioration, fuel, batteries, age and temperature),
#        away (stored outpost raids, reports, controls and deterministic outcomes),
#        recycle (six forced recycles in place: fast perf check of the 1 s recycle budget),
#        gen (our 750x750 start window: tile lookup, biomes, determinism, continuity, poles, wrap walls, idle perf).
#   powershell -ExecutionPolicy Bypass -File Tools\selftest.ps1 -Mode gen -OutDir maintenance\2026-12-09\m1-gen\run
# -Biome <BiomeDef> (e.g. TemperateForest) starts on that biome, for comparable perf runs.
# Build first: dotnet build -c Release (in Source\), which deploys to the game's Mods\OpenWorld.
param(
    [Parameter(Mandatory = $true)][string]$Mode,
    [int]$Size = 750,
    [string]$OutDir = "",
    [int]$TimeoutSeconds = 1200,
    [string]$Biome = ""
)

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
    $wanted = @("brrainz.harmony", "ludeon.rimworld", "ludeon.rimworld.royalty", "ludeon.rimworld.ideology",
                "ludeon.rimworld.biotech", "ludeon.rimworld.anomaly", "ludeon.rimworld.odyssey", "matt.openworld")
    $active.RemoveAll()
    foreach ($id in $wanted) { $li = $cfg.CreateElement("li"); $li.InnerText = $id; [void]$active.AppendChild($li) }
    $cfg.Save($modsConfig)

    $gameArgs = @("-quicktest", "-openWorldSelfTest=$Mode", "-openWorldSize=$Size")
    if ($Biome) { $gameArgs += "-openWorldBiome=$Biome" }
    $p = Start-Process -FilePath (Join-Path $game "RimWorld.exe") -ArgumentList $gameArgs -PassThru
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

if ($OutDir) {
    New-Item -ItemType Directory -Force $OutDir | Out-Null
    Copy-Item $log (Join-Path $OutDir "Player-$Mode-$Size.log") -Force
    Get-ChildItem $shots -Filter "owtest_*.png" -ErrorAction SilentlyContinue |
        Where-Object { $_.LastWriteTime -gt $started } |
        ForEach-Object { Move-Item $_.FullName (Join-Path $OutDir $_.Name) -Force }
}
