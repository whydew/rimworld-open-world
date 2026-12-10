# Milestone 5 results: summarized events while away, and chunk loaders

Evidence: `maintenance/2026-12-10/m5-final3/<mode>/` and `maintenance/2026-12-10/m5-rerun2/<mode>/` (git-ignored), with `Player-<mode>-750.log` and `owtest_*.png` screenshots in each folder. Every run uses a 750² window and `-Biome TemperateForest`.

## Acceptance runs (2026-12-10, final build `7179059`)

| Mode | Result | Red errors | What it proves |
|---|---|---|---|
| `away` | 37/0 | 0 | New. An outpost chunk (player walls, a battery, a torch, steel) and a control chunk (the same, unowned) are stored, then their unload tick is pushed back 30 days. On reload exactly one raid is reported, for the outpost only. The damaged and destroyed buildings and the stolen steel match the report, the control chunk is unchanged, and one letter arrives. Replaying the same chunk, tick and fixture gives the same outcome. Under one day elapsed or a zero chance gives no raid; the default 4%/day chance is deterministic. Regions, pathing and fog stay valid in the restored chunk. Passed in four suite runs. |
| `loader` | 48/0 | 0 | New. A loader near the colonists adds no window. Colonists 6 chunks away: the loader splits into a groupless window that owns its chunk, and a meat stack there keeps rotting (the chunk ticks, never stored). Save/load keeps both windows, the loader, every chunk hash and ownership. Colonists coming back merge the windows. Fast travel splits the loader off first and keeps its chunk loaded, and a player animal beside the loader still travels. Destroying the loader closes its window and stores the chunk. Ownership, wrap edge, fog, regions and jobs are checked at every step. Passed in every run since the fog fix (eight runs). |
| `travel` | 44/0 | 0 | Milestone 4 settlements and fast travel unchanged. |
| `windows` | 29/0 | 0 | Milestone 3 split, handover and merge unchanged. |
| `recycle` | 10/0 | 0 | Recycle budget unchanged. |
| `catchup` | 44/0 | 0 | Catch-up math unchanged (raids are off here, since it asserts exact numbers). |
| `chunks` | 268/0 | 0 | Storage checks unchanged; mean recycle 433 ms. |
| `seam` | 31/0 | 0 | Torus pathing, rooms, fog and drawing unchanged. |
| `gen` | 249/0 | 0 | Generation and determinism unchanged. |
| `player` | 122/0 | 0 | Caravans off and follow-cam unchanged. |

## How it works

- **Raids while away** (`Source/AwayEvents.cs`): when catch-up restores a stored chunk that holds a player building (an "outpost"), it rolls once for a raid: 4% per whole elapsed day, seeded by the chunk and its unload tick. A raid hits each player building with a 50% chance for 20–120% of its max HP (destroyed at 0; a casket holding a pawn keeps 1 HP). It steals each item stack with a 50% chance. Pawns are never touched. Every decision is drawn before anything changes. Reports are saved and sent as one "Raided while away" letter per reload batch.
- **Chunk loaders** (`Defs/ChunkLoader.xml`, `Source/Windows.cs`): a 1×1 building (100 steel, 4 components). A spawned player loader is an *anchor* of its window, like a colonist. Clustering, split, rebalance, merge, recentring and the recycle guard all use anchors. A loader 6+ chunks from every colonist splits into its own groupless window, which keeps its 15×15 chunks running. Colonists coming back merge it again. A window with no anchors closes into the start map. Fast travel splits loaders off first.

## Fixes along the way

- **Generator wild plants (Milestone 1 bug).** About 30% of generated wild plants were ones vanilla never places there: Odyssey water plants off their terrain tags, and Biotech's polluted-only plants on clean ground. They all slowly died, and each death cost ~2.5 ms of whole-map list removal. As game time passed this made a second window cost ~8×: 184 TPS against 517 TPS for one window. `ChunkGenerator` now filters plants as vanilla `CanEverPlantAt` does. Dying plants dropped to zero.
- The first raid replay differed: `Destroy(KillFinalize)` spends the seeded `Rand` on leavings. All decisions are now drawn first.
- Codex review (4 findings, all fixed): casket occupants could be hurt by a raid; pending raid reports were lost on save/load; a loader chained to the group (within 5 chunks) could be recycled away by the colonists' recentring; fast travel could leave behind an animal standing beside a loader.
- A suite run on one world found a settlement pawn's hauled corpse left in a slot that had just been made foreign. `Pawn.DeSpawn` ends its job and drops what it carried after the snapshot is captured. `UnloadMany` now sweeps the leaving cells after the batched despawn and moves such drops into that cell's snapshot. Stopping every job in the chunk first was tried and rejected: it changed settlement and visitor behaviour and caused red errors.
- Relocate now logs phase laps. The 12–14 s trip home is chunk generation, not the arrival search. One earlier 123 s relocate didn't recur.

## Perf (dense forest)

- A raid resolves in 11–49 ms per outpost.
- Loader window: one window 449–573 TPS (1.4–1.6 ms/tick); with a far loader window 314–484 TPS (1.9–3.3 ms/tick), +3.0–3.3 GB private memory and +1.7–1.9 GB GC heap. The loader split takes 6–8 s in one frame (as any split).
- Fast travel: 1.8–3.4 s to explored land, 12–16 s into unexplored land.

## Known gaps

- Raids are a paper rule: no raider faction, no fight and no corpses. Pawns in a stored chunk are never hurt, and nothing is captured.
- Each far-off loader costs a whole 750² map, and there is no cap on loaders. A loader split runs in one frame.
- A groupless loader window is a player map, so vanilla incidents (raids, visitors) can target it with no one there to defend.
- All Milestone 1–4 gaps still stand (see their results docs and [assumptions-to-review.md](assumptions-to-review.md)).
