# Vanilla map features in Open World

User report: steam geysers, ancient exostrider remains, ancient dangers, ancient ruins, the void monolith and the anima tree are missing from the start window and never appear while exploring.

## Cause

Vanilla places all six with map `GenStep`s: `MapCommonBase` (`ScatterRuinsSimple`, `SteamGeysers`) and `Base_Player` (`ScatterShrines`, `AnimaTrees`, `AncientExostriderRemains`, `VoidMonolith`). The Open World start map runs only `OpenWorld_Chunks`, `FindPlayerStartSpot`, `ScenParts` and `Fog` (`Defs/MapGeneration.xml`; `Patch_OpenWorldGenSteps` drops every other step), and `ChunkGenerator` has no scatter pass. Nothing ever placed them.

Two root causes, two PRs:
- Per-map scatterers with a density (geysers, ruins, ancient dangers) need a per-chunk pass in chunk generation.
- Start-only features that vanilla places once (exostrider remains, monolith, anima tree) need their steps in the start pipeline.

## Log

- 2026-12-14: Expedition baseline for `main` (f930fd7) started in `maintenance/2026-12-14/start-features/bench-before`.
- `ChunkFeatures` runs vanilla's own `ScatterRuinsSimple`, `ScatterShrines` and `SteamGeysers` per fresh chunk. Each chunk gets a seed from its address, a cell search confined to the chunk (8-cell margin, ruins and shrines wholly inside), its own `UsedRects`, per-chunk counts from the vanilla per-10k densities, and special-thing spacing counted within the chunk only. Ancient dangers use vanilla's non-starting-map rate (25%). Skipped on water tiles, poles, settlement clearings and landmark scratch passes.
- `features` run 1: ruins never appeared in explored chunks. Vanilla scatters before its fog step and `GenConstruct.CanPlaceBlueprintAt` refuses fogged cells and cells near the map edge. An explored chunk is fogged when it generates, and a torus window's physical edge is not a world edge. `ChunkFeatures` now lifts the chunk's fog while scattering (restoring it after) and ignores `InNoBuildEdgeArea`/`CloseToEdge` inside its scope, so a chunk's contents no longer depend on when or in which slot it generated.
- `features` run 5 (`maintenance/2026-12-14/start-features/features5`): 23 passed, 0 errors. Start window 23 geysers and 35 ruins; 118 explored chunks added 21 geysers and 41 ruins; a forced ancient danger (with a test outcrop, since the quick-test map is flat) spawned 6 caskets and its warning trigger inside its chunk; regeneration, snapshot and save/load hashes match.
- Expedition "after" run 1 (`bench-after`, killed by a shell timeout, partial): recycle generation rose from ~70 ms to 300–2,600 ms. Timing showed 5.3 s of 5.4 s ruin scatter was plant despawns, each a whole-map list scan. Chunk plants are now decided in the same pass (same random sequence) but spawned after ore and features, as vanilla's plant step follows its scatterers; cells a feature took are skipped. Ruin scatter fell to 0.57 s per 118 chunks.
- A forced shrine's dormant mechs made save/load log `Faction.OfPlayer` NREs: stored-chunk pawns load with the game components, before the world. `Patch_NeedsBeforeWorld` (`Source/SnapshotSave.cs`) skips the needs tracker's constructor-time needs list in that window; the saved list replaces it immediately.
- `gen` mode's scratch-slot wipe now despawns undestroyable things (geysers).
- Regressions `regress4`: features 24, gen 147, chunks 503, recycle 178, fidelity 137, loader 84; all clean.
- Expedition `bench-after2` vs main `bench-before2` (both have main's pre-existing GC timing failures; compared with a guard-less copy of `compare-expedition.ps1`): recycle generation is cheaper (mean 65 vs 79 ms, worst 313 vs 1,975 ms), but all.seconds 482 vs 399 (+21%), tps 150 vs 172, wallMsPerTick 6.7 vs 5.8, allocatedMB +20%. Ablation run (`bench-ablate`, features off via `OW_ABLATE_FEATURES=1`, patches on) in progress to separate content from patch overhead.
- Ablations: `bench-ablate` (no features, patches on) seconds 412.5, tps 174.1 — the patches cost nothing. `bench-nogeysers` (ruins and shrines only) seconds 416.8, tps 167.4. Post-run fps: main 201, no features 204, no geysers 200, all features 73.5. A start-window probe (spray, puffs, geyser ticks toggled; ~2,500 puffs/s at ultrafast) showed no tps difference, so `bench-after3` repeats the full-features run to test whether `bench-after2` was an outlier.
- `bench-after3` (full features, current code, colony fixture fixed): seconds 403.6 vs main 398.9 (+1.2%), tps 169.6 vs 172.3, p99 100.3 vs 97.9 ms, allocatedMB equal, post fps 198.6 vs 200.8; 8 timing failures, the same pre-existing GC-pause recycle/handover/section steps as main, 0 errors. `bench-after2` was the outlier: its colony fixture failed to destroy a steam geyser inside the base, leaving it spraying under the camera. Recycle generation stays cheaper than main (plants after features).
- Final `features` 24/0 and `gen` 147/0 on the committed code (`maintenance/2026-12-14/start-features/final`).

## Not done here

- Start-only features (exostrider remains, void monolith, anima tree) are the follow-up PR.
- Ideology's ancient junk steps and other special trees were not in the report and are out of scope.
