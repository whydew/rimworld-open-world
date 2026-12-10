# Open World: final summary (Milestones 0–5)

All six milestones of [open-world-design.md](open-world-design.md) are done. Each one is proven in the running game by `Tools/selftest.ps1` self-tests, with zero red errors in `Player.log`. The work ran unattended. Every decision made without you is a row in **[assumptions-to-review.md](assumptions-to-review.md)**; that is the file to read first.

## Pull requests (stacked, oldest first)

| Milestone | PR | Base |
|---|---|---|
| 0 Wrap-edge spike | [#1](https://github.com/whydew/rimworld-open-world/pull/1) | `main` |
| 0 Option C: the map as a cylinder | [#2](https://github.com/whydew/rimworld-open-world/pull/2) | #1 |
| 1 One window, one group | [#3](https://github.com/whydew/rimworld-open-world/pull/3) | #2 |
| 2 Catch-up math + recycle budget | [#4](https://github.com/whydew/rimworld-open-world/pull/4) | #3 |
| 3 Many windows | [#5](https://github.com/whydew/rimworld-open-world/pull/5) | #4 |
| 4 Settlements and fast travel | [#6](https://github.com/whydew/rimworld-open-world/pull/6) | #5 |
| 5 Events while away, chunk loaders | [#7](https://github.com/whydew/rimworld-open-world/pull/7) | #6 |

Merge them in order: each PR's diff is only its own milestone.

## What each milestone delivered

- **0: Wrap-edge spike** ([results](milestone-0-results.md)). The moving wrap edge and slot recycling work with plain vanilla systems. The fixed map seam that "local = global mod size" creates was fixed by making the map a torus ("option C"): pathing, regions, rooms, fog, drawing, gas, fire, power, temperature and blight all cross it. 750² is the window size.
- **1: One window, one group** ([results](milestone-1-results.md)). A global chunk grid on a cylinder (east–west wraps, polar ice north and south). Deterministic first-visit chunk generation from tile data (terrain, rock, plants, rivers, roads, animals). Exact snapshot save/load of chunks that leave the window. Caravans are disabled, and there is a follow-cam.
- **2: Catch-up math** ([results](milestone-2-results.md)). A recycle fits the 1 s budget (dense forest ~0.45 s, from 1.07 s). Restored chunks catch up on elapsed time: rot, plant growth and lifespan, deterioration, fuel, battery drain, animal aging and room temperature.
- **3: Many windows** ([results](milestone-3-results.md)). A group 6+ chunks away splits into its own map. Each chunk has exactly one owner, and shared chunks hand over to the nearer group. Groups that come back together merge, and the start map always survives.
- **4: Settlements and fast travel** ([results](milestone-4-results.md)). Vanilla settlements are built into their chunks with BaseGen. Settlements and landmarks become destinations when discovered. Free, instant fast travel moves a window's whole group, and a world-screen overlay shows explored land, windows, groups and destinations.
- **5: Events while away and chunk loaders** ([results](milestone-5-results.md)). Stored outposts can be raided on paper when you come back, reported in one letter. A chunk-loader building keeps a far-off chunk running in its own groupless window. Milestone 5 also fixed a Milestone 1 generator bug: wild plants that vanilla never places were dying en masse, which made a second window ~8× slower over time.

## How to check it yourself

Close RimWorld, then from the repo root run `powershell -ExecutionPolicy Bypass -File Tools\selftest.ps1 -Mode <mode> -Biome TemperateForest`. There are ten modes: `away`, `loader`, `travel`, `windows`, `recycle`, `catchup`, `chunks`, `seam`, `gen`, `player`. Build first with `dotnet build -c Release` in `Source/`. A pass logs `[OWTEST] DONE … failed=0 errors=0`.

## Known gaps

- **One-frame hitches.** Splits (~8 s on dense forest), fast travel into unexplored land (12–16 s), settlement generation (0.5–8 s) and loader splits all run in one frame.
- **Memory and save size.** Each window or far-off loader is a whole 750² map (~3 GB private memory each on dense forest), with no cap. A snapshot is ~400–570 KB and a save ~230–270 MB.
- **Vanilla map-edge assumptions.** Edge raids, visitors and map exits still use vanilla edge logic. Map-wide lords and quests aren't part of a chunk.
- **Chunk borders.** A multi-cell thing that straddles a chunk border is owned by its root cell's chunk. Plans and absorbed-map bills don't cross windows. Chunk ownership doesn't wrap addresses (two groups a whole circumference apart).
- **Scope cuts.** Catch-up skips hunger, pregnancy, snow, wild plant regrowth, power grids and weather. Raids while away are a paper rule (no fight or corpses, pawns untouched). Landmark contents aren't generated. A relocated window keeps its old tile's climate. A settlement's world object doesn't react to its base being destroyed in the chunk.
- **Open design questions** from the design doc remain your call: fast-travel cost, how settlements evolve, how world-level events choose a location, weather per window, a window cap, and the tunables (raid odds, loader cost).
