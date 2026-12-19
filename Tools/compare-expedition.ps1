# Compare only complete, clean runs. Pass the two -OutDir paths from selftest.ps1.
param(
    [Parameter(Mandatory)][string]$After,
    [string]$Before,
    [double]$MaxExcessMsPer10kTicks = -1,
    [switch]$RequireCleanMachine
)
$ErrorActionPreference = 'Stop'

function Read-Expedition([string]$Directory) {
    $logs = @(Get-ChildItem -LiteralPath (Join-Path $Directory 'expedition') -Filter 'Player-expedition-*.log')
    if ($logs.Count -ne 1) { throw "Expected one expedition log in $Directory" }
    $lines = Get-Content -LiteralPath $logs[0].FullName
    if ($lines -match ' ERROR |Exception|\[OWTEST\] FAIL' -or
        !($lines -match '\[OWTEST\] DONE mode=expedition .* failed=0 errors=0$')) {
        throw "Incomplete or failed expedition in $Directory"
    }
    $result = @{ metrics = [ordered]@{}; machineClean = $true; memoryGateInfo = $null }
    $stalls = @{}
    $worst = 0.0
    $excess = 0.0
    foreach ($line in $lines) {
        if ($line -match 'INFO: expedition stall from=(\d+) to=(\d+) ms=([\d.]+) phase=(\w+) view=(\w+) tick=\d+ ticks=\d+ windows=\d+ ops=([^ ]+) allocatedBytes=-?\d+ gcPauseMs=[\d.]+ gen2=\d+ simulationMs=[\d.]+ mapMs=[\d.]+ loadingMs=[\d.]+(?: gen2PauseMs=[\d.]+)?$') {
            $frame = [int]$Matches[2]
            $duration = [double]$Matches[3]
            if ($frame -le [int]$Matches[1] -or $stalls.ContainsKey($frame) -or $duration -lt 300) {
                throw "Invalid or duplicate stall ending at frame $frame in $Directory"
            }
            $stalls[$frame] = $duration
            $worst = [math]::Max($worst, $duration)
            $excess += $duration - 300
        }
        if ($line -match 'perf job op=(\w+) steps=\d+ frames=\d+ wallMs=([\d.]+) worstStepMs=([\d.]+)') {
            $op = $Matches[1]
            $result.metrics["$op.jobs"] += 1
            $result.metrics["$op.totalWallMs"] += [double]$Matches[2]
            $result.metrics["$op.worstStepMs"] = [math]::Max([double]$result.metrics["$op.worstStepMs"], [double]$Matches[3])
        }
        if ($line -match 'perf hitch op=(\w+) frames=(\d+) worstFrameMs=([\d.]+)') {
            $result.metrics["$($Matches[1]).frames"] = [int]$Matches[2]
            $result.metrics["$($Matches[1]).worstFrameMs"] = [double]$Matches[3]
        }
        if ($line -match 'INFO: expedition route (.*)$') { $result.route = $Matches[1] }
        if ($line -match 'PASS: expedition colony structures=(\d+) buildings=(\d+) items=(\d+)') {
            $result.structures = $Matches[1]
            $result.metrics['setup.buildingWealth'] = [int]$Matches[2]
            $result.metrics['setup.itemWealth'] = [int]$Matches[3]
        }
        if ($line -match 'expedition workforce colonists=(\d+) totalWealth=(\d+) resolution=(\d+x\d+)') {
            $result.workload = "$($Matches[1])/$($Matches[3])"
            $result.metrics['setup.totalWealth'] = [int]$Matches[2]
        }
        if ($line -match 'PASS: expedition merged workers=20 mined=(\d+) peak=(\d+) resumes=(\d+)') {
            $result.metrics['all.mined'] = [int]$Matches[1]
            $result.metrics['all.peakWindows'] = [int]$Matches[2]
            $result.metrics['all.resumes'] = [int]$Matches[3]
        }
        if ($line -match 'INFO: expedition machineMemory (.*)$') {
            $result.machineMemory = $Matches[1]
            if ($Matches[1] -match 'highExternalLoad=True') { $result.machineClean = $false }
        }
        if ($line -match 'INFO: expedition memoryGate (.*)$') {
            $result.memoryGateInfo = $Matches[1]
            if ($Matches[1] -match 'clean=False') { $result.machineClean = $false }
        }
        if ($line -match 'INFO: expedition (?:metrics|smoothness|cost) scope=(\w+) (.*)$') {
            $scope = $Matches[1]
            $values = $Matches[2]
        } elseif ($line -match '\[OWTEST\] perf summary mode=expedition (.*)$') {
            $scope = 'post'
            $values = $Matches[1]
        } else { continue }
        foreach ($pair in [regex]::Matches($values, '(?:^| )(\w+)=(-?\d+(?:\.\d+)?)(?= |$)')) {
            $result.metrics["$scope.$($pair.Groups[1].Value)"] = [double]::Parse($pair.Groups[2].Value, [cultureinfo]::InvariantCulture)
        }
    }
    if (!$result.route -or !$result.structures -or !$result.workload -or !$result.metrics['all.mined']) {
        throw "Missing expedition setup or merge in $Directory"
    }
    foreach ($scope in 'all','outbound','return','home','trade','caravan','foot','post') {
        if (!$result.metrics.Contains("$scope.fps")) { throw "Missing $scope measurements in $Directory" }
    }
    $result.normal = $result.metrics.Contains('normal.fps')
    if (!$result.normal -and ($lines -match 'scope=normal_')) { throw "Incomplete normal probe in $Directory" }
    if ($result.normal) {
        foreach ($view in 'home','trade','caravan','foot') {
            if ($result.metrics["normal_$view.ticks"] -lt 180) { throw "Incomplete normal probe for $view in $Directory" }
        }
    }
    # Older baselines have aggregate frame metrics only.
    if ($lines -match 'expedition (stall |smoothness |cost )') {
        $m = $result.metrics
        if (!$m.Contains('all.excessMsPer10kTicks') -or !$m.Contains('all.excessMs') -or !$m.Contains('all.worstMs') -or
            (!$stalls.Count -and $m['all.worstMs'] -gt 300) -or
            $m['all.ticks'] -le 0 -or $stalls.Count -ne $m['all.over300'] -or
            ($stalls.Count -and [math]::Abs($worst - $m['all.worstMs']) -gt 0.006) -or
            [math]::Abs($excess - $m['all.excessMs']) -gt (0.001 + 0.00005 * $stalls.Count) -or
            [math]::Abs($excess * 10000 / $m['all.ticks'] - $m['all.excessMsPer10kTicks']) -gt (0.001 + 0.5 * $stalls.Count / $m['all.ticks'])) {
            throw "Incomplete or inconsistent expedition stall records in $Directory"
        }
    }
    return $result
}

if ($Before) {
    . (Join-Path $PSScriptRoot 'expedition-visibility.ps1')
    Assert-VisibleExpedition $Before
    Assert-VisibleExpedition $After
}
$current = Read-Expedition $After
if (!$current.machineClean) {
    $memDetail = if ($current.memoryGateInfo) { $current.memoryGateInfo } else { $current.machineMemory }
    $msg = "Expedition run in $After flagged for high external machine memory load ($memDetail)"
    if ($RequireCleanMachine) { throw $msg }
    Write-Warning $msg
}
if ($Before) {
    $previous = Read-Expedition $Before
    if (!$previous.machineClean) {
        $memDetail = if ($previous.memoryGateInfo) { $previous.memoryGateInfo } else { $previous.machineMemory }
        $msg = "Baseline expedition run in $Before flagged for high external machine memory load ($memDetail)"
        if ($RequireCleanMachine) { throw $msg }
        Write-Warning $msg
    }
    if ($previous.normal -ne $current.normal) { throw 'Normal probe setting differs between runs' }
    if ($previous.route -cne $current.route -or $previous.structures -ne $current.structures -or
        $previous.workload -ne $current.workload) {
        throw 'Expedition route, size, seed, building count, population or resolution differs between runs'
    }
}
$keys = @($current.metrics.Keys)
if ($Before) { $keys += @($previous.metrics.Keys | Where-Object { !$current.metrics.Contains($_) }) }
$rows = foreach ($key in $keys) {
    $old = $null
    $change = $null
    $percent = $null
    $value = $current.metrics[$key]
    if ($Before) { $old = $previous.metrics[$key] }
    if ($null -ne $old -and $null -ne $value) {
        $change = [math]::Round($value - $old, 3)
        if ($old -ne 0) { $percent = [math]::Round(100 * ($value - $old) / $old, 2) }
    }
    [pscustomobject]@{ Metric=$key; Before=$old; After=$value; Delta=$change; Percent=$percent }
}
$path = Join-Path $After 'expedition.csv'
$rows | Export-Csv -LiteralPath $path -NoTypeInformation -Encoding UTF8
$rows | Where-Object { $_.Metric -match '^all\.|^post\.|\.fps$|\.tps$|\.p99Ms$' } | Format-Table -AutoSize
Write-Output "Full report $path"
if ($MaxExcessMsPer10kTicks -ge 0 -and (!$current.metrics.Contains('all.excessMsPer10kTicks') -or
    $current.metrics['all.excessMsPer10kTicks'] -gt $MaxExcessMsPer10kTicks)) {
    throw "Expedition stall budget exceeded or unmeasured (limit $MaxExcessMsPer10kTicks ms per 10000 ticks)"
}
