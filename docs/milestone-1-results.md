# Milestone 1 results: one window, one group

Evidence: `maintenance/2026-12-10/m1-accept/<mode>/` (git-ignored). Each folder holds `Player-<mode>-750.log` and the `owtest_*.png` screenshots. All runs use a 750² window (15×15 chunks of 50 cells) and `CellsPerTile` 250.

## Acceptance runs (2026-12-10, one full suite)

| Mode | Result | Red errors | What it proves |
|---|---|---|---|
| `seam` | 31/0 | 0 | Torus pathing, regions, rooms, gas, fog and draw across the x seam, the z seam and the corner. Corner draw is 240 FPS with 3 ghost passes. |
| `gen` | 249/0 | 0 | Deterministic chunk generation from tile data: terrain, rock, plants, rivers, roads, animals, poles and fog. 225 chunks average 10 ms; 542 TPS idle on AridShrubland. |
| `player` | 123/0 | 0 | Caravans are gone, and the follow-cam holds across both seams. Recycles take 0.3–0.9 s here. |
| `chunks` | 258/1 | 0 | Recycling in 4 directions, exact snapshot round trip (marked chunk hash `D2B0D8AF…` on leave and on return), save/load of the window and all snapshots, ownership, the stash under the wrap edge, the straggler rule, and regions valid after each recycle. |

The single `chunks` fail is the 1 s budget, on the densest world seen (about 1,470 things per chunk). The recycle average was 1,074 ms: about 750 ms is vanilla `DeSpawn` bookkeeping for about 23k things (roughly 32 µs each), about 150 ms is generation, and about 100 ms is regions. Medium worlds average 0.67 s (stage 4–5 run). The miss is accepted for now and logged in [assumptions-to-review.md](assumptions-to-review.md); the first task of Milestone 2 is to fix it.

## Perf (dense world)

- 721 TPS while idle, 10.5 GB private memory, 3.0 GB GC heap.
- One snapshot is about 570 KB, and the save is about 272 MB with every snapshot inlined. The save size is a known gap.

## Known gaps (carried forward)

- Multi-cell things that straddle a chunk border are owned by their root cell's chunk.
- Deleted zone and area identities aren't restored.
- Map-wide lord and quest state isn't part of a chunk.
- Save size (above).
- Edge raids still use vanilla map-edge spawning.
- Only one torus map exists (Milestone 3 adds more windows).
- Ghost labels draw only once (no wrap).
