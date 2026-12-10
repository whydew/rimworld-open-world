# Milestone 3 results: many windows

Evidence: `maintenance/2026-12-10/m3-final/<mode>/` (git-ignored), with `Player-<mode>-750.log` and `owtest_*.png` screenshots in each folder; earlier `windows` passes are in `maintenance/2026-12-10/m3-windows/run7` and `run8`. Every run uses a 750² window and `-Biome TemperateForest`.

## Acceptance runs (2026-12-10, final build)

| Mode | Result | Red errors | What it proves |
|---|---|---|---|
| `windows` | 29/0 | 0 | New. A colonist teleported 6 chunks away splits into a second map. The nearer window takes a marked chunk with identical content, and a stockpile twin with the same label holds its cell. The new window recycles 5 times; the colonist can still path. Save/load with two windows keeps every loaded and stored chunk hash and both ownership tables. Walking back, the shared chunks hand over chunk by chunk, then the windows merge: all colonists are on the start map, the marked chunk is back unchanged in its original stockpile, regions are valid, and the absorbed world object is gone. The ownership invariant holds after every step. |
| `recycle` | 10/0 | 0 | Single-window recycle unchanged: mean 606 ms, max 807 ms on this world. |
| `catchup` | 44/0 | 0 | Catch-up math unchanged (33 ms per chunk). |
| `chunks` | 292/0 | 0 | Milestone 1–2 storage checks, with auto-split off so the straggler warning is still tested. Mean recycle 449 ms. |
| `seam` | 31/0 | 0 | Torus pathing, rooms, gas, fog and drawing are unchanged. |
| `gen` | 249/0 | 0 | Generation unchanged; 538 TPS idle. |
| `player` | 121/0 | 0 | Caravans off and follow-cam unchanged. |

## How it works

- **One slot layout.** Every window is a 750² map with local cell = global cell mod 750, so a chunk sits in the same slot in every window. A handover never rebases, and a pawn keeps its local cell when it changes map.
- **Ownership.** Each slot is owned or foreign. A foreign slot holds another window's chunk and is filled with impassable, fogged `OpenWorld_Void` terrain. Invariant (`Windows.CheckOwnership`): every chunk inside any window's range has exactly one owner, and an owned chunk is never also in `ChunkStore`.
- **Window manager** (`Source/Windows.cs`, every 30 ticks): recentre each window; split a cluster of colonists 6+ chunks from the rest into a new map; rebalance shared chunks to the nearer group (2-chunk hysteresis); merge the newer window into the older one when the groups are within 3 chunks.
- **Handover** moves chunks between maps with the existing batched capture/unload/restore. It lifts a wrap edge only when the moved chunks come within 5 cells of it.
- **Zones and areas** that cross into another map join a twin with the same type and label (settings copied). A merge rewrites stored snapshots to point at the survivor's twins.

## Fixes along the way

- Codex review (5 of 6 findings fixed): a merge now hands chunks to a third window that still covers them; items dropped by a stopped job during unload join their cell's snapshot (this also affected plain recycles); splits and merges wait while a colonist carries a pawn; pawns that leave a window inside a chunk leave their lord; the wrap-edge lift catches multi-cell things next to the edge.
- `RestoreGrids` now notifies Odyssey's `WaterBodyTracker` when it writes water terrain directly. A stale water body had thrown a red error on a later `SetTerrain`.
- `ChunkSnapshot.ContentLines` exposes what the content hash compares, so a self-test mismatch names the differing cells and things.

## Perf (dense forest)

- Two windows: 360–500 TPS, ~10.2 GB private memory, 4.4 GB GC heap. One window: 538 TPS idle.
- Split: ~8.5 s in one frame (map allocation ~1 s, ~180 unexplored chunks generated ~6 s, a 45-chunk handover ~1.1 s).
- Merge: ~1.4 s. Rebalance handover of 3–12 chunks: 140–410 ms.

## Known gaps

- A split runs in one frame (~8.5 s on dense forest). It isn't spread over frames.
- Chunk ownership doesn't wrap addresses, so two groups a whole circumference apart could each load the same chunk.
- Plans don't cross windows. Bills that point at an absorbed map's zone lose it.
- There's no cap on the number of windows; each costs a full 750² map.
- All Milestone 1–2 gaps still stand (multi-cell ownership at chunk borders, map-wide lords and quests, save size, vanilla edge raids, catch-up scope).
