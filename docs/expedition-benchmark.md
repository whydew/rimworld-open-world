# Expedition performance benchmark

Use the same version of the benchmark on both revisions. Build and deploy each revision using the project's normal Release build before running it. Close other RimWorld instances. Keep the machine, display, game version, DLC, zoom and graphics settings consistent. Let the visible window run unattended.

## Capture and compare

Run from the project root in PowerShell. Choose new output directories for each pair of runs. Use absolute paths for runs in different worktrees.

```powershell
$root = "maintenance/$(Get-Date -Format yyyy-MM-dd)/pr-performance"
powershell -ExecutionPolicy Bypass -File Tools/selftest.ps1 -Mode expedition -OutDir "$root/before"

# After building and deploying the changed revision
powershell -ExecutionPolicy Bypass -File Tools/selftest.ps1 -Mode expedition -OutDir "$root/after" -CompareTo "$root/before"
```

The runner uses a separate save directory and launches the game visibly. `-Hidden` runs the same route without a window. Use it for GC and memory checks only, never for benchmark comparisons. It uses the installed game by default. Supply `-GameDir` for a separate RimWorld installation containing the build under test. The runner records the SHA-256 of the deployed OpenWorld DLL in `build.sha256`. Each run produces `expedition/Player-expedition-550.log` and a clean run produces `expedition.csv`.

The runner writes `visible` or `hidden` to `visibility.txt` in each run directory. Both `-CompareTo` and standalone comparisons require two visible runs. For an older run without this file, check the original launch command or run notes. Only if they confirm a visible launch, create the missing file with `Set-Content -LiteralPath "$root/before/visibility.txt" -Value visible` (adjust the directory as needed). Otherwise rerun visibly. A single-run report without `-Before` still works for hidden or unmarked logs.

To compare existing logs, run the following command.

```powershell
powershell -ExecutionPolicy Bypass -File Tools/compare-expedition.ps1 -Before "$root/before" -After "$root/after"
```

## Workload

- The default seed is `openworld`, coverage is 100%, and the window is 550 by 550 cells. The selector checks the planet grid for a tropical rainforest or swamp with a tradeable settlement three edges away and no closer settlement. The east and west destinations also require three passable steps.
- The base contains one of each player-buildable building definition with a designation category, including research-locked types. It uses default materials, attachment walls and open aisles. Structures are spawned directly. Power, fuel and normal placement prerequisites are outside this workload. The game recounts wealth and the fixture adds silver only if buildings and items fall short of 50,000.
- Twenty miners work renewable steel deposits. The other six colonists leave together as a trading caravan carrying 1,000 silver, a second caravan and a drafted pair on foot. Both caravans use on-map travel. The driver resumes paused marches on their existing routes and counts these actions in `all.resumes`. It gathers lagging members on foot after the caravan leader arrives. The test checks the purchase against both inventory balances and waits for four separate windows before ordering the return. It requires all six travelers back within 30 cells of home, both caravans disbanded and one live window.
- God mode, player protection, replenished needs, disabled incidents and no overnight caravan rest isolate the workload. The travel interval uses ultrafast speed. The camera follows home, trade, caravan and foot in that order for 7.5 wall-clock seconds each. Loading delays count toward the measured time.

## Reading the report

Start with `all.seconds`, `all.tps`, `all.fps`, `all.p99Ms` and `all.peakPrivateMB`. Check tick counts and job counts alongside elapsed time. A faster trip can result from different pathing. Repeat runs on each revision and compare medians before attributing small changes to a PR. The world and route are fixed, but pawn generation, prices, pathfinding and frame scheduling can vary.

The report groups measurements by outbound and return legs and by camera view. These scopes overlap. Memory peaks are sampled once per second. Frame percentiles use wall time between updates. Loading job wall times include queueing and can overlap. The separate `post` probe runs after the merge and uses the shared normal-speed FPS, ultrafast TPS and save/load measurements. Its run-wide worst frame includes setup. Use `all.worstMs` for travel alone.

Delta is after minus before. Percent uses the before value as denominator and stays blank for zero baselines. Higher throughput and lower latency generally indicate improvement. The comparator rejects failed or incomplete logs and incompatible setups. It does not apply the vanilla idle-map budget.

## Presenting results

After merging PRs, render the benchmark series inline with `html_preview` then `html_render` (theme CSS variables, no outer background or outer card, fixed chart height):

1. **KPI strip**: four summary cards (`Check Failures`, `all.seconds`, `all.allocatedMB`, `all.peakPrivateMB`) comparing the starting baseline to the final merged revision.
2. **Trend charts**: two dual-axis SVG line charts across all runs in the merge sequence — (`all.seconds` + `all.tps`) and (`all.p99Ms` + `all.allocatedGB`).
3. **Per-run table**: compact table of every run (`Pass/Fail`, `all.seconds`, `all.ticks`, `all.tps`, `all.fps`, `all.p99Ms`, `all.allocatedMB`, `all.peakPrivateMB`, `post.fps`, `post.tps`) plus a short note on tick-count variance or intentional workload additions.

Keep the reply below the rendered visual to concise takeaways and file links not already shown on the page.

## Investigating stalls

Use `all.excessMsPer10kTicks` to compare time lost to severe stalls at similar workloads. A 900 ms interval contributes 600 ms before normalization. Check `all.over300`, `all.worstMs`, TPS, ticks, mined work, job counts and peak memory alongside it. A run with very different work needs a repeat. To enforce a measured budget, pass `-MaxExcessMsPer10kTicks <limit>` to the comparator. The limit applies to the after run. Older logs remain readable but cannot pass a budget without the new measurements.

Search the run log for `INFO: expedition stall`. Each interval over 300 ms has one record, including unmarked gaps (`ops=unknown`) and script work. Frame endpoints delimit the whole interval, which may span multiple updates. Operations are observations, not necessarily causes. Simulation, map and loading times include GC. Never add GC pauses to those times. The older `perf slowframe` diagnostic intentionally covers only eligible loading frames.

`expedition collection` records the latest completed blocking or background Gen2 collection seen when sampling. Live MB estimates heap size minus fragmentation. Window, snapshot, frozen image and pending mesh counts are sampled when the collection is observed. Several collections between samples can collapse into one record. `expedition cost` totals wall time and current-thread allocations by operation. Loader work can include snapshot capture, grid decoding, explicit mesh regeneration and frozen image work. The latter counts replacements whose JPEG bytes match the prior image. These totals overlap.

For a separate normal-speed experiment, run the same command with `-NormalProbe` in a new directory. At the four destinations, the camera visits home, trade, caravan and foot for at least 180 game ticks each before the return. Inspect `normal` and `normal_home`, `normal_trade`, `normal_caravan`, `normal_foot`. The combined run includes this extra work and can only be compared with another probe run. Run `Tools/test-expedition-report.ps1` to exercise the report checks without the game.

The expedition checks that the trade dialog opens on the negotiator's map before the camera script resumes. A queued planet render before the purchase fails that check. The normal probe also opens the planet manually after travel. Its opening time includes five frames and any intervening long event.

Search for `expedition location count` to see the actual ticks and timings of location generation checks. Their schedule depends on the planet layer's hash. After travel, `expedition locations layer=` compares occupied-tile counts with full scans for generated locations and a representative object definition on each populated layer. The full scans run outside the travel timer.
