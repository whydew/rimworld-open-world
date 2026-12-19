# Open World: final summary (Milestones 0–12)

All thirteen milestones of [open-world-design.md](open-world-design.md) are done. Each one is proven in the running game by `Tools/selftest.ps1` self-tests, with zero red errors in `Player.log`. The work ran unattended. Every decision made without you is a row in **[assumptions-to-review.md](assumptions-to-review.md)**; that is the file to read first.

## Pull requests (stacked, oldest first)

| Milestone | PR | Base |
|---|---|---|
| 0 Wrap-edge spike | [#1](https://github.com/whydew/rimworld-open-world/pull/1) (merged) | `main` |
| 0 Option C: the map as a cylinder | [#2](https://github.com/whydew/rimworld-open-world/pull/2) (merged) | #1 |
| 1 One window, one group | [#3](https://github.com/whydew/rimworld-open-world/pull/3) (merged) | #2 |
| 2 Catch-up math + recycle budget | [#4](https://github.com/whydew/rimworld-open-world/pull/4) (merged) | #3 |
| 3 Many windows | [#5](https://github.com/whydew/rimworld-open-world/pull/5) (merged) | #4 |
| 4 Settlements and fast travel | [#6](https://github.com/whydew/rimworld-open-world/pull/6) (merged) | #5 |
| 5 Events while away, chunk loaders | [#7](https://github.com/whydew/rimworld-open-world/pull/7) (merged) | #6 |
| Review decisions, plan for 6–11 | [#8](https://github.com/whydew/rimworld-open-world/pull/8) | `main` |
| 6 Vanilla baseline test | [#9](https://github.com/whydew/rimworld-open-world/pull/9) | #8 |
| 7 Seamless loading | [#10](https://github.com/whydew/rimworld-open-world/pull/10) | #9 |
| 8 Small loader windows | [#11](https://github.com/whydew/rimworld-open-world/pull/11) | #10 |
| 9 World fidelity | [#12](https://github.com/whydew/rimworld-open-world/pull/12) | #11 |
| 10 Fuller catch-up and settings | [#13](https://github.com/whydew/rimworld-open-world/pull/13) | #12 |
| 11 Vanilla parity | [#14](https://github.com/whydew/rimworld-open-world/pull/14) | #13 |
| 12 Logo, banner and README | [#15](https://github.com/whydew/rimworld-open-world/pull/15) | #14 |

Merge the open ones in order: each PR's diff is only its own milestone.

## What each milestone delivered

- **0: Wrap-edge spike** ([results](milestone-0-results.md)). The moving wrap edge and slot recycling work with plain vanilla systems. The fixed map seam that "local = global mod size" creates was fixed by making the map a torus ("option C"): pathing, regions, rooms, fog, drawing, gas, fire, power, temperature and blight all cross it. 750² is the window size.
- **1: One window, one group** ([results](milestone-1-results.md)). A global chunk grid on a cylinder (east–west wraps, polar ice north and south). Deterministic first-visit chunk generation from tile data (terrain, rock, plants, rivers, roads, animals). Exact snapshot save/load of chunks that leave the window. Caravans are disabled, and there is a follow-cam.
- **2: Catch-up math** ([results](milestone-2-results.md)). Restored chunks catch up on elapsed time: rot, plant growth and lifespan, deterioration, fuel, battery drain, animal aging and room temperature.
- **3: Many windows** ([results](milestone-3-results.md)). A group 6+ chunks away splits into its own map. Each chunk has exactly one owner, and shared chunks hand over to the nearer group. Groups that come back together merge.
- **4: Settlements and fast travel** ([results](milestone-4-results.md)). Vanilla settlements are built into their chunks with BaseGen. Settlements and landmarks become destinations when discovered. Free, instant fast travel moves a window's whole group, and a world-screen overlay shows explored land, windows, groups and destinations.
- **5: Events while away and chunk loaders** ([results](milestone-5-results.md)). Stored outposts can be raided on paper when you come back, reported in one letter. A chunk-loader building keeps a far-off chunk running.
- **6: Vanilla baseline test** ([results](milestone-6-results.md)). A `baseline` self-test runs vanilla with no mods on the same 750² map, biome and seed. Every mode ends with the same perf probe and is compared against it.
- **7: Seamless loading** ([results](milestone-7-results.md)). Splits, merges, fast travel, recycles and settlement generation run as main-thread jobs of about 6 ms of steps per frame, built then swapped in. Every loading frame stays under vanilla's worst frame (351 ms).
- **8: Small loader windows** ([results](milestone-8-results.md)). A window held only by chunk loaders is a small fixed map (3×3 chunks for one loader), absorbed when a colonist's window comes near.
- **9: World fidelity** ([results](milestone-9-results.md)). A window's climate follows the tile under its centre. Landmark tile mutators (lakes, ruins…) run when a landmark's 5×5-chunk area first generates.
- **10: Fuller catch-up and settings** ([results](milestone-10-results.md)). Catch-up adds expected weather, snow, wild plant regrowth, power grids and player animal hunger. A mod settings page controls away raids.
- **11: Vanilla parity** ([results](milestone-11-results.md)). Removed maps no longer leak, snapshots are compressed, content density matches vanilla, idle native pools are trimmed. Memory is at most 1.29× vanilla, saves are smaller (one mode 1.09×), loads are 5× faster, and tick cost matches vanilla at equal game age.
- **12: Logo, banner and README** ([results](milestone-12-results.md)). `About/Preview.png`, `About/ModIcon.png`, `About/About.xml` with a player description, and a [README](../README.md) that doubles as the Steam Workshop page. The full suite, including `chunks`, passes.

## How to check it yourself

Build with `dotnet build -c Release` in `Source/` (and in `Baseline/` for the `baseline` mode); each build deploys to the game's Mods folder. Then from the repo root run `powershell -ExecutionPolicy Bypass -File Tools\selftest.ps1 -Modes away,loader,travel,windows,recycle,catchup,chunks,seam,gen,player,fidelity,droppods` for a parallel functional run (each mode gets an isolated `-savedatafolder` and log under `maintenance/<date>/run-*/` without touching your real `ModsConfig.xml`, and `-Modes` defaults to `-NoPerf`). Pass `-Parallel N` to override the RAM-based concurrency limit, or `-Mode <mode> -Perf` to run a single mode sequentially with `PerfProbe.Summary` and baseline comparison. A pass logs `[OWTEST] DONE … failed=0 errors=0` with zero red errors, and (when `-Perf` is active) `perf hitch budget … PASS` in `<OutDir>\<mode>\perf-vs-baseline.txt`. `baseline` rewrites `Tools/perf-baseline-TemperateForest.txt`; don't commit that change.

## Known gaps

- **Performance edges.** The end-probe 1× frame is over vanilla's in four modes (56–82 ms vs 18–30 ms). Private memory after closing windows is up to 1.26× vanilla's. Plant density is measured in 11 biomes ([plant-density.md](plant-density.md)); swamps, cold bog and extreme desert are not.
- **Vanilla map-edge assumptions.** Edge raids, visitors and map exits still use vanilla edge logic; a fixed loader window has real edges. Map-wide lords and quests aren't part of a chunk.
- **Chunk borders.** A multi-cell thing that straddles a chunk border is owned by its root cell's chunk. Plans and absorbed-map bills don't cross windows. Chunk ownership doesn't wrap addresses (two groups a whole circumference apart).
- **Scope cuts.** Catch-up weather is an average (no storms, fires or game conditions); only player animals get hungry; power nets crossing a chunk border only self-discharge. Raids while away are a paper rule. Ordinary tiles' mutators (rivers, coasts, caves) are approximated by our generator; mutator `extraGenSteps` are skipped.
- **Other mods.** Caches of other mods keyed by `Map` aren't swept when a window closes. Mods that cache cell positions or assume a fixed map may break.
- **Open design questions** from the design doc remain your call: how settlements evolve, where a colony starts, and how world-level events choose a location.
