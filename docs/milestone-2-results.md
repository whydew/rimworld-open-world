# Milestone 2 results: catch-up math

Evidence: `maintenance/2026-12-10/m2-final/<mode>/` (git-ignored). Each folder holds `Player-<mode>-750.log` and the `owtest_*.png` screenshots. Every run uses a 750² window and `-Biome TemperateForest` (the dense biome that missed the budget in Milestone 1; the start is the first settleable forest tile of a random world).

## Acceptance runs (2026-12-10, final build)

| Mode | Result | Red errors | What it proves |
|---|---|---|---|
| `recycle` | 10/0 | 0 | New fast perf check: six forced recycles in place. Mean 464 ms, max 596 ms, ~22k things unloaded per recycle. Seam-room border cells stay in bounds. |
| `catchup` | 44/0 | 0 | A 10-day gap applied on reload: crop growth matches the formula (0.01 → 0.958), roofed crop unchanged, ages advanced, raw meat rotted away, wood lost 5 HP, torch fuel and battery drained, deer aged, a plant past its lifespan died, the enclosed room reset to the seasonal outdoor temperature. Zero elapsed is an exact no-op. 32 ms per chunk. |
| `chunks` | 275/0 | 0 | Milestone 1's storage checks, now within budget: mean recycle 466 ms (Milestone 1: 1,074 ms). Catch-up is off here so the frozen-hash check still proves byte-exact storage. |
| `seam` | 31/0 | 0 | Torus pathing, rooms, gas, fog and drawing are unchanged (corner draw 240 FPS). |
| `gen` | 249/0 | 0 | Rerun on two more worlds after tightening the fog check (below). |
| `player` | 127/0 | 0 | Caravans stay off; follow-cam works across both seams. |

## What changed

- **Recycle budget.** Profiling showed that vanilla `DeSpawn` was only ~200 ms per recycle. The real cost was our `BatchRemoval` pre-pass, which scanned ~1.9 M whole-map list entries once per chunk (17 passes per recycle). The leaving strip now unloads in one pass (`ChunkSnapshot.UnloadMany`) that scans only lists able to hold a doomed def. Dense-forest mean went from 1,074 ms to 450–470 ms.
- **Catch-up** (`Source/CatchUp.cs`): one deterministic pass per restored chunk after the region rebuild. It uses elapsed = now − `UnloadTick` and the chunk tile's seasonal temperature. It covers rot, plant growth, age and lifespan, leafless, outdoor deterioration (including corpse apparel), passive fuel, battery self-discharge, animal aging, and temperature reset for rooms wholly inside the chunk.
- **Fixes found along the way:** `ClearCell` now clears the temperature cache, so a slot can't inherit the previous chunk's room temperature. `Room.BorderCells` now wraps on the torus; a generated room on the seam had caused a red out-of-bounds error. The `gen` fog check now asserts zero fogged cells reachable from the start, so legitimately sealed rock pockets don't count.
- Self-test `-Biome <BiomeDef>` makes perf runs comparable.

## Perf (dense forest)

- Recycle: mean ~465 ms (one frame). Catch-up: ~30 ms per restored chunk.
- 331–578 TPS after save/load in `chunks`; 10.2 GB private memory, 3.1 GB GC heap (unchanged from Milestone 1).
- Snapshot ~417 KB; save ~263 MB (a known gap, unchanged).

## Known gaps (carried forward)

- Catch-up v1 skips hunger, pregnancy, snow, wild plant regrowth, power grids and weather. See [assumptions-to-review.md](assumptions-to-review.md).
- All Milestone 1 gaps still stand: chunk-border multi-cell ownership, deleted zones, map-wide lords and quests, save size, vanilla edge raids, a single window, and ghost labels.
