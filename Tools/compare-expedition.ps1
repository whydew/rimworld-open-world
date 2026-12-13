# Compare only complete, clean runs. Pass the two -OutDir paths from selftest.ps1.
param(
    [Parameter(Mandatory)][string]$After,
    [string]$Before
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
    $result = @{ metrics = [ordered]@{} }
    foreach ($line in $lines) {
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
        if ($line -match 'INFO: expedition metrics scope=(\w+) (.*)$') {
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
    return $result
}

$current = Read-Expedition $After
if ($Before) {
    $previous = Read-Expedition $Before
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
