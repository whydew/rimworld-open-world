# Unattended local release verification. All game launches use isolated saves.
param(
    [string]$OutDir = "maintenance/$(Get-Date -Format yyyy-MM-dd)/release-$(Get-Date -Format HHmmss)",
    [string]$CompareTo,
    [string]$FixtureSave,
    [ValidateSet('all','build','regression','dlc','mods','migration','expedition','year')]
    [string]$Phase = 'all',
    [string[]]$Mods = @('sarg.smartspeed','Jaxe.Bubbles','dubwise.dubsmintminimap')
)
$ErrorActionPreference = 'Stop'
if (Get-Process RimWorld -ErrorAction SilentlyContinue) { throw 'RimWorld is already running' }
if (Test-Path -LiteralPath $OutDir) { throw 'Choose a fresh evidence directory' }
$root = (New-Item -ItemType Directory -Path $OutDir).FullName
$results = [System.Collections.Generic.List[object]]::new()
function Record-Result($Name, $Success) {
    $results.Add([pscustomobject]@{check=$Name; passed=[bool]$Success})
    $results | Export-Csv "$root/results.csv" -NoTypeInformation
    Write-Output "$Name $Success"
}
function Invoke-Scenario([string]$Name, [string]$Mode, [string[]]$Options = @()) {
    if (Get-Process RimWorld -ErrorAction SilentlyContinue) { throw 'RimWorld already running' }
    $test = if ($Mode -in 'year','expedition','autosave') { '-Mode' } else { '-Modes' }
    # PowerShell 5 converts redirected native stderr into errors. Record the exit codes and keep going.
    $ErrorActionPreference = "Continue"
    & powershell -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot/selftest.ps1" $test $Mode -Parallel 1 -OutDir "$root/$Name" @Options *> "$root/$Name.log"
    $ok = $LASTEXITCODE -eq 0
    & python "$PSScriptRoot/check-release-evidence.py" "$root/$Name/$Mode" *> "$root/$Name.evidence"
    Record-Result $Name ($ok -and $LASTEXITCODE -eq 0)
}
'INCOMPLETE' | Set-Content "$root/status.txt"
Push-Location "$PSScriptRoot/.."
try {
    git rev-parse HEAD | Set-Content "$root/revision.txt"
    git status --short | Add-Content "$root/revision.txt"
    dotnet build Source -c Release *> "$root/build.log"
    Record-Result build ($LASTEXITCODE -eq 0)
    if (!$results[0].passed) { throw 'Release build failed' }
    (Get-FileHash Assemblies/OpenWorld.dll).Hash | Add-Content "$root/revision.txt"
    dotnet build Baseline -c Release -p:DeployDir=none *> "$root/baseline.log"
    Record-Result baseline ($LASTEXITCODE -eq 0)
    dotnet test Tests -c Release -p:DeployDir=none *> "$root/unit.log"
    Record-Result unit ($LASTEXITCODE -eq 0)
    powershell -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot/test-expedition-report.ps1" *> "$root/report-test.log"
    Record-Result report ($LASTEXITCODE -eq 0)
    if ($Phase -in 'all','regression') {
        foreach ($mode in 'ui,lap,splitcheck,caravan,commitment,legacysave,defeat,windows,catchup,complex,travel,site,flood,handoverdefeat,away,loader,fidelity,stream,gravship,endgame,raid,seam,chunks,gen,features,player,trade,droppods,recycle'.Split(',')) {
            Invoke-Scenario $mode $mode
        }
        Invoke-Scenario glowforest gen @('-FullWorld','-Biome','Glowforest')
    }
    if ($Phase -in 'all','dlc') {
        Invoke-Scenario core travel @('-CoreOnly')
        foreach ($dlc in 'royalty','ideology','biotech','anomaly','odyssey') {
            Invoke-Scenario $dlc travel @('-DlcOnly',$dlc)
        }
        Invoke-Scenario expansions travel
    }
    if ($Phase -in 'all','mods') {
        $packages = @($Mods | ForEach-Object { $_ -split ',' })
        foreach ($package in $packages) {
            if ($package -notmatch '^[a-zA-Z0-9_.-]+$') { throw "Invalid package $package" }
            Invoke-Scenario "mod-$package" ui @('-ExtraMods',$package)
        }
        Invoke-Scenario combined ui @('-ExtraMods',($packages -join ','))
    }
    if ($Phase -in 'all','migration') {
        if ($FixtureSave -and (Test-Path -LiteralPath $FixtureSave -PathType Leaf)) {
            (Get-FileHash $FixtureSave).Hash | Set-Content "$root/fixture.sha256"
            Invoke-Scenario migration autosave @('-FixtureSave',(Resolve-Path $FixtureSave).Path)
        } else { Record-Result missingFixture $false }
    }
    if ($Phase -in 'all','expedition') {
        if ($CompareTo) {
            Invoke-Scenario expedition expedition @('-CompareTo',$CompareTo)
            $ErrorActionPreference = "Continue"
            powershell -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot/compare-expedition.ps1" -Before $CompareTo -After "$root/expedition" -RequireCleanMachine *> "$root/comparison.log"
            $ErrorActionPreference = "Stop"
            Record-Result comparison ($LASTEXITCODE -eq 0)
        } else {
            Invoke-Scenario expedition expedition
            Record-Result missingComparison $false
        }
    }
    if ($Phase -in 'all','year') { Invoke-Scenario year year }
} finally { Pop-Location }
$status = if ($results | Where-Object { !$_.passed }) { 'FAIL' } else { 'PASS' }
"$Phase $status" | Tee-Object -FilePath "$root/status.txt"
if ($status -eq 'FAIL') { exit 1 }
