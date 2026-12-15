# Multi-cell things across a window's map edge

Pre-existing issue from the Biomes! Caverns work (`docs/biomes-caverns-log.md` on PR #50): a landmark start logged `Tried to spawn Table2x4c… out of bounds at (8, 0, 0)` from `ChunkSnapshot.RestoreSteps`.

## Log

- 2026-12-14: Cause. A snapshot's multi-cell thing is owned by its root cell's chunk, but its footprint can reach into the next chunk. A moving (torus) window keeps the chunk below its z = 0 row across the map edge, so the footprint leaves the map. Fixed windows already shifted such a thing inward; torus windows spawned it out of bounds and lost it.
- Repro: new `gen` check restores a north-facing `Table2x4c` at the bottom row of a window-edge chunk. On `main` (f930fd7) it logs the same red error (`maintenance/2026-12-14/start-features/repro2-seam`).
- Fix: `RestoreSteps` shifts any thing whose footprint leaves the map inward, in every window, and logs it. Each shift is saved with the thing, so it happens once.
- After: `gen,chunks,windows,loader,recycle` 148/504/163/84/178 passed, 0 failed, 0 errors (`fix2-seam`). The table lands at (60, 0, 1).
- Not changed: a footprint that crosses into a loaded neighbour chunk still overlaps that chunk (ownership follows Position, the documented known gap). The "Known gap" capture warning stays.
