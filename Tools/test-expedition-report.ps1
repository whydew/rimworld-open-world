# Exercise the report reader without starting a second copy of the game.
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot "../maintenance/$(Get-Date -Format yyyy-MM-dd)/report-tests/$([guid]::NewGuid())"
$reader = Join-Path $PSScriptRoot 'compare-expedition.ps1'
function Write-Fixture([string]$Name, [string[]]$Records) {
    $dir = Join-Path $root $Name
    New-Item -ItemType Directory -Path "$dir/expedition" -Force | Out-Null
    @(
        '[OWTEST] INFO: expedition route seed=test'
        '[OWTEST] PASS: expedition colony structures=250 buildings=100 items=10'
        '[OWTEST] INFO: expedition workforce colonists=26 totalWealth=100 resolution=1280x800'
        '[OWTEST] PASS: expedition merged workers=20 mined=40 peak=4 resumes=0'
        foreach ($scope in 'outbound','return','home','trade','caravan','foot') {
            "[OWTEST] INFO: expedition metrics scope=$scope fps=20"
        }
        $Records
        '[OWTEST] perf summary mode=expedition fps=60'
        '[OWTEST] DONE mode=expedition size=550 passed=1 failed=0 errors=0'
    ) | Set-Content "$dir/expedition/Player-expedition-550.log"
    Set-Content "$dir/visibility.txt" 'visible'
    return $dir
}
function Assert-Rejected([string]$Reason, [scriptblock]$Action) {
    try { & $Action | Out-Null } catch {
        if ($_.Exception.Message -match $Reason) { return }
        throw
    }
    throw "Expected rejection matching $Reason"
}
try {
    $all = '[OWTEST] INFO: expedition metrics scope=all fps=20 ticks=20000 worstMs=900.00 over300=2'
    $total = '[OWTEST] INFO: expedition smoothness scope=all excessMs=700.000 excessMsPer10kTicks=350.000'
    $tail = 'allocatedBytes=0 gcPauseMs=0.00 gen2=0 simulationMs=10.00 mapMs=0.00 loadingMs=0.00'
    $gap = "[OWTEST] INFO: expedition stall from=1 to=5 ms=400.0000 phase=outbound view=foot tick=1 ticks=0 windows=4 ops=unknown $tail"
    $merge = "[OWTEST] INFO: expedition stall from=7 to=8 ms=900.0000 phase=return view=home tick=5 ticks=1 windows=2 ops=merge,handover $tail"
    $legacy = Write-Fixture legacy @($all)
    $valid = Write-Fixture valid @($all,$total,$gap,$merge)
    & $reader -Before $legacy -After $valid -MaxExcessMsPer10kTicks 350 | Out-Null
    $runner = Join-Path $PSScriptRoot 'selftest.ps1'
    # Stop at launch and verify the recorded visibility matches the window style.
    function Start-Process($FilePath, $ArgumentList, [switch]$PassThru, $WindowStyle) {
        throw "Fixture launch $WindowStyle"
    }
    New-Item -ItemType Directory -Path "$root/Mods/OpenWorld/Assemblies" -Force | Out-Null
    Set-Content "$root/Mods/OpenWorld/Assemblies/OpenWorld.dll" 'fixture'
    foreach ($hide in $false,$true) {
        $style = if ($hide) { 'Hidden' } else { 'Normal' }
        $expected = if ($hide) { 'hidden' } else { 'visible' }
        $out = "$root/launch-$style"
        Assert-Rejected "Fixture launch $style" { & $runner -Mode expedition -Hidden:$hide -GameDir $root -OutDir $out }
        if ((Get-Content "$out/visibility.txt") -ne $expected) { throw "Wrong visibility for $style" }
    }
    $hidden = Write-Fixture hidden @($all,$total,$gap,$merge)
    Set-Content "$hidden/visibility.txt" 'hidden'
    & $reader -After $hidden | Out-Null
    Assert-Rejected 'Hidden expeditions' { & $runner -Mode expedition -Hidden -CompareTo $valid -GameDir $root }
    Assert-Rejected 'Only visible' { & $runner -Mode expedition -CompareTo $hidden -GameDir $root }
    Assert-Rejected 'Only visible' { & $reader -Before $hidden -After $valid }
    Assert-Rejected 'Only visible' { & $reader -Before $valid -After $hidden }
    Remove-Item -LiteralPath "$legacy/visibility.txt"
    Assert-Rejected 'Missing visibility' { & $reader -Before $legacy -After $valid }
    Assert-Rejected 'Missing visibility' { & $reader -Before $valid -After $legacy }
    Set-Content "$legacy/visibility.txt" 'unknown'
    Assert-Rejected 'Only visible' { & $reader -Before $legacy -After $valid }
    $zero = Write-Fixture zero @($all.Replace('900.00 over300=2','300.00 over300=0'),$total.Replace('700','0').Replace('350','0'))
    & $reader -After $zero -MaxExcessMsPer10kTicks 0 | Out-Null
    Assert-Rejected 'budget exceeded' { & $reader -After $valid -MaxExcessMsPer10kTicks 349 }
    Assert-Rejected 'inconsistent' { & $reader -After (Write-Fixture missing @($all,$total,$gap)) }
    Assert-Rejected 'duplicate' { & $reader -After (Write-Fixture duplicate @($all,$total,$gap,$gap)) }
    Assert-Rejected 'inconsistent' { & $reader -After (Write-Fixture worst @($all.Replace('900','901'),$total,$gap,$merge)) }
    Assert-Rejected 'inconsistent' { & $reader -After (Write-Fixture sum @($all,$total.Replace('700','701'),$gap,$merge)) }
    $normal = foreach ($scope in 'normal','normal_home','normal_trade','normal_caravan','normal_foot') {
        "[OWTEST] INFO: expedition metrics scope=$scope fps=60 ticks=180"
    }
    $probe = Write-Fixture probe (@($all,$total,$gap,$merge) + $normal)
    Assert-Rejected 'Normal probe setting' { & $reader -Before $valid -After $probe }
    Assert-Rejected 'Incomplete normal probe' { & $reader -After (Write-Fixture partial @($all,$normal[0])) }
    $gen2Stall = "[OWTEST] INFO: expedition stall from=9 to=10 ms=500.0000 phase=return view=home tick=10 ticks=1 windows=1 ops=recycle $tail gen2PauseMs=180.00"
    $withGen2Pause = Write-Fixture gen2pause @($all.Replace('900.00 over300=2','500.00 over300=1'),$total.Replace('700','200').Replace('350','100'),$gen2Stall,'[OWTEST] INFO: expedition memoryGate clean=True externalMB=4000.0 peakLoadMB=14000.0 thresholdMB=28674.9 highLoadGen2=0')
    & $reader -After $withGen2Pause -RequireCleanMachine | Out-Null
    $dirtyMachine = Write-Fixture dirtymachine @($all,$total,$gap,$merge,'[OWTEST] INFO: expedition memoryGate clean=False externalMB=21000.0 peakLoadMB=29000.0 thresholdMB=28674.9 highLoadGen2=1')
    Assert-Rejected 'high external machine memory load' { & $reader -After $dirtyMachine -RequireCleanMachine }
    Write-Output 'Expedition report checks passed'
} finally {
    $parent = (Resolve-Path "$PSScriptRoot/../maintenance").Path
    $path = (Resolve-Path -LiteralPath $root).Path
    if ($path.StartsWith($parent + [IO.Path]::DirectorySeparatorChar)) { Remove-Item -LiteralPath $path -Recurse -Force }
}
