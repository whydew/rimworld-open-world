# Assumptions to review

Decisions made without the user (2026-12-09 onward, work continuing unattended). Each is the top assumption at the time; change any of them later.

| Date | Milestone | Assumption | Where |
|---|---|---|---|
| 2026-12-09 | 1 | The window recentres only when the group is 2+ chunks off centre (hysteresis), so the "too far apart" limit is 11 chunks, not 12. | `Source/Window.cs` `UpdateWindow` |
| 2026-12-09 | 1 | Generated plants spawn with `respawningAfterLoad: true`, skipping vanilla's spawn-time leafless check (their long tick does it later). | `Source/ChunkGenerator.cs` |
| 2026-12-09 | 1 | Dense-forest biomes cost up to ~9 ms/tick at 750² (vanilla-like density); accepted for now, no density cap. | Milestone 1 log |
| 2026-12-10 | 1 | Snapshots are ~370 KB per chunk and a 750² window save is ~140 MB; accepted for now (no extra compression or pruning). | `Source/ChunkStore.cs`, Milestone 1 results |
| 2026-12-10 | 1 | A recycle runs in one frame (avg ~0.5–0.7 s, up to ~1.4 s on dense forest); not spread over frames because the average met the 1 s budget. | `Source/Window.cs` `Recycle` |
| 2026-12-10 | 1 | The self-test's walk driver stops a walker after 7 orders with no progress (targets can sit in rock/water); the `chunks` test tops up needs during long walks. | `Source/Window.cs`, `Source/SelfTest.cs` |
| 2026-12-10 | 1 | The 1 s recycle budget is met on medium worlds (avg 0.67 s) but missed on the densest forest (avg 1.07 s, despawn ≈ 32 µs/thing across vanilla bookkeeping). Accepted for Milestone 1; first task of Milestone 2 is to batch more of the despawn or spread a recycle over frames. The `chunks` test still reports FAIL when the average is over 1 s. | `Source/ChunkStore.cs` `Unload`, `Source/Window.cs` `Recycle` |
| 2026-12-10 | 1 | The z walk in the `chunks` test is 4 chunks (with the 2-chunk dead zone a 3-chunk walk can give only one recycle). | `Source/SelfTest.cs` |
| 2026-12-10 | 2 | The recycle budget is fixed by batching (one removal pass per 15-chunk strip), not by spreading a recycle over frames; a dense-forest recycle averages ~0.5 s in one frame. | `Source/ChunkStore.cs` `UnloadMany`, `Source/Window.cs` `Recycle` |
| 2026-12-10 | 2 | Catch-up v1 covers temperature reset, rot, plant growth/age/lifespan, outdoor deterioration, passive fuel burn, battery self-discharge (5 W) and animal aging. Skipped: hunger (no off-map foraging, it would starve all wildlife), pregnancy, snow, wild plant regrowth, power grids. | `Source/CatchUp.cs` |
| 2026-12-10 | 2 | Catch-up uses the chunk tile's seasonal temperature (no daily cycle, no weather) for every thing, indoors or out; roofed plants don't grow (unpowered sunlamps); growth assumes the vanilla 55% non-resting day; rain is ignored. | `Source/CatchUp.cs` |
| 2026-12-10 | 2 | The `chunks` self-test disables catch-up so it still proves byte-exact snapshot storage; the `catchup` mode proves the math. | `Source/SelfTest.cs` |
| 2026-12-10 | 2 | Gaps of a year or more use the tile's annual mean temperature (one sampled year), not the exact sequence of seasons. | `Source/CatchUp.cs` |
| 2026-12-10 | 3 | Windows overlap after a split; the shared chunks go to the nearer group (handover when the other group is 2+ chunks closer). The other window's chunks show as impassable, fogged void. | `Source/Windows.cs` |
| 2026-12-10 | 3 | A group splits off when it is 6+ chunks (300 cells) from the rest; windows merge when groups are within 3 chunks and the newer group fits inside the older window. The older map (the start colony) always survives a merge. | `Source/Windows.cs` |
| 2026-12-10 | 3 | Zones and areas crossing into another window join a twin with the same type and label (settings copied); plans don't cross windows. Bills pointing at an absorbed map's zone lose that zone. | `Source/ChunkStore.cs` |
| 2026-12-10 | 3 | No hard cap on the number of windows; each one costs a full 750² map. | `Source/Windows.cs` |
| 2026-12-10 | 3 | The `chunks` self-test turns auto-split off so it still checks the "too far apart" straggler rule. | `Source/SelfTest.cs` |
| 2026-12-10 | 3 | A split runs in one frame: ~8.5 s on dense forest, mostly generating the new window's unexplored chunks (the same cost as starting a map). Not spread over frames yet. | `Source/Windows.cs` `Split` |
| 2026-12-10 | 3 | Known gap: chunk addresses aren't wrapped for ownership, so two groups a whole planet circumference apart (one walked around the world) could each load the same chunk. Needs a circumference that is a multiple of 15 chunks; deferred. | `Source/Window.cs` `InRange` |
| 2026-12-10 | 3 | A pawn that leaves a window inside a chunk (stored or handed over) leaves its lord, as if it exited the map. A split or merge waits while a colonist is carrying another pawn. | `Source/ChunkStore.cs` `UnloadMany`, `Source/Windows.cs` |
| 2026-12-10 | 4 | Settlements are placed with vanilla BaseGen (34–38 cells, the settlement's faction, pawns and a defend lord) in the chunk holding the tile centre, when that chunk first generates. The world object stays as the globe marker; destroying the base in a chunk doesn't remove it. | `Source/ChunkGenerator.cs`, `Source/Destinations.cs` |
| 2026-12-10 | 4 | Landmarks are fast-travel destinations only; their tile mutators (lakes, ruins…) aren't generated into chunks. | `Source/Destinations.cs` |
| 2026-12-10 | 4 | A destination is discovered when a colonist comes within 1 chunk of it. The start chunk is a "Landing site" destination, discovered from the start. | `Source/Destinations.cs` |
| 2026-12-10 | 4 | Fast travel is instant and free. It moves the whole group of a window (player pawns incl. animals and prisoners); no stragglers. It is refused while an active hostile threat is within 100 cells of a traveller, a traveller carries a pawn, or a colonist is inside a building (e.g. a cryptosleep casket). Settlements are arrived at from the chunk south of them. | `Source/FastTravel.cs` |
| 2026-12-10 | 4 | Fast travel relocates the group's window in one frame (stores or hands over all its chunks, regenerates at the destination); the map's parent tile, and so its climate, stays where it was. | `Source/Windows.cs` `Relocate` |
| 2026-12-10 | 4 | Odyssey's water-body tracker can keep a body whose cell count outlived its cells (seen once in `windows` after save/load); a guard drops that body instead of throwing. Its fish population is lost. Root cause not found. | `Source/ChunkStore.cs` `Patch_StaleWaterBody` |
| 2026-12-10 | 5 | Away raids: only stored chunks holding a player-faction building ("outposts") roll, once per reload, 4% per whole elapsed day (`1-(0.96^days)`), seeded by chunk and unload tick. A raid damages each player building with 50% chance (20–120% of max HP, destroyed at 0) and steals each item stack with 50% chance. Pawns are never touched. One letter per reload batch. | `Source/AwayEvents.cs` |
| 2026-12-10 | 5 | Chunk loader: a 1×1 building (100 steel, 4 components, no power, no research). It is an anchor of its window like a colonist; 6+ chunks from every colonist it splits into a groupless window (a whole 750² map), which merges back when colonists return and closes when the loader is gone. Fast travel splits loaders off first. No cap on loaders. | `Defs/ChunkLoader.xml`, `Source/Windows.cs` |
| 2026-12-10 | 5 | A window with no colonists and no loader closes (chunks stored), except the start map, which always survives. | `Source/Windows.cs` |
| 2026-12-10 | 5 | Self-tests keep away raids on except `catchup`, which asserts exact catch-up numbers. | `Source/SelfTest.cs` |
| 2026-12-10 | 6 | The vanilla baseline runs with one measurement-only mod (`matt.openworld.baseline`: no Harmony, no patches, no defs; a `GameComponent` and a start-up hook). Vanilla `-quicktest` can't give a 750², fixed-seed map without a patch, and log/dev-mode timing can't give TPS, frame times or save/load numbers. All official DLCs stay on in both runs. | `Baseline/`, `docs/milestone-6-log.md` |
| 2026-12-10 | 6 | Every self-test (and the baseline) now uses a fixed world seed `openworld` (30% coverage, Crashlanded, Cassandra Rough) and `Tools/selftest.ps1` defaults to `-Biome TemperateForest`; before, the seed was random. | `Source/Perf/QuickStart.cs`, `Tools/selftest.ps1` |
| 2026-12-10 | 6 | The comparable numbers come from one probe at the end of each mode: 10 s at 1× (fps, worst frame), 10 s at Ultrafast (TPS, ms/tick), memory after a GC, then save and reload. "Run worst frame" covers the whole test outside loading screens. The baseline file is per biome and machine-specific (`Tools/perf-baseline-<Biome>.txt`). | `Source/Perf/PerfProbe.cs` |
| 2026-12-10 | 7 | "Vanilla's worst frame" is the baseline's `runWorstFrameMs` (351 ms). Each self-test measures a hitch worst frame: the worst frame in which loading work (recycle, split, merge, handover, relocate, settlement, close) ran, excluding frames where only the test script works. Background steps take ~6 ms of each frame. | `Source/Perf/PerfProbe.cs`, `Source/Loading.cs` |
| 2026-12-10 | 7 | Loading jobs run on the main thread, one at a time, about one chunk per step; RimWorld's map API isn't thread-safe, so "background" means spread over frames. Any queued work finishes inside the save's loading screen; nothing in flight is saved. | `Source/Loading.cs` |
| 2026-12-10 | 7 | A split or fast travel builds its window first and swaps the group in when it's done, a few seconds after the trigger (the group stays in its old window meanwhile). No split prediction before the existing 6-chunk trigger. Chunks the new group takes over from the old window move after the swap, nearest first. | `Source/Windows.cs` |
| 2026-12-10 | 7 | The start map is never removed: when its group leaves, its chunks are stored and it stays as an empty "idle shell" that the next split or fast travel reuses. | `Source/Windows.cs` |
| 2026-12-10 | 7 | Settlement chunks get no wild plants or natural rock inside the base area (BaseGen would clear them), and BaseGen runs one symbol per step. | `Source/ChunkGenerator.cs`, `Source/Settlements.cs` |
| 2026-12-10 | 7 | Rebuilding the meshes of visible sections is capped at about 6 ms per frame, shared by every map. Sections that changed recently can show their old mesh for a few frames, and the arrival area is warmed before a fast-travel swap. | `Source/WindowMeshes.cs`, `Source/WindowMeshWork.cs` |
| 2026-12-10 | 7 | On window maps, once more than 12,000 cells change in one batch, path data is rebuilt in full (about 80 ms) instead of cell by cell (about 7 µs per cell). | `Source/PathDataBatch.cs` |
| 2026-12-10 | 7 | All window maps share one ground-scatter point set, so the pebble and grass decoration layout repeats per 750² window. | `Source/WindowMeshes.cs` |
| 2026-12-10 | 7 | While loading jobs run, the process-wide GC latency mode is `SustainedLowLatency`, and the default returns when they finish. It costs about 15% ms/tick, so it stays off in normal play. A GC is also forced under the loading screen after a save loads. Without these, blocking gen-2 collections paused frames for 1.5–2.2 s on a heap of about 4 GB. | `Source/Loading.cs` |
| 2026-12-10 | 7 | After a save loads, loading jobs wait 5 playable frames. The first frame after a load is slow on its own (about 1.7 s, plus the old heap's GC). Those frames are not counted as loading hitches. | `Source/Loading.cs` |

## Decisions from review (2026-12-10)

| Topic | Decision |
|---|---|
| Fast travel cost | Keep it instant and free. |
| Window cap / memory | No total cap. Groupless chunk-loader windows use a small map, not 750². |
| Hitches (split, fast travel, settlement gen) | Loading must be seamless, so the player never notices it. Pre-generate chunks and windows in the background, spread over many frames, before they're needed. |
| Away raids | Keep the paper rule. Add an on/off toggle and odds and damage sliders in mod settings. |
| Relocated window climate | The climate updates to the tile the group traveled to. |
| Catch-up scope | Add wild plant regrowth, snow and weather, power grids, and player animal hunger. |
| Landmarks | Run the vanilla tile mutators when a landmark's chunk first generates. |
| Performance target | Performance must match vanilla RimWorld with no mods: the same TPS, frame time, memory and save/load time. Every self-test's `[OWTEST] perf` lines are compared against a vanilla baseline. |
