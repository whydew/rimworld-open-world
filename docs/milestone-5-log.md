# Milestone 5: summarized events while away, and chunk loaders — task log

Branch `t3/milestone-5`, stacked on `t3/milestone-4` (PR #6). Design: [open-world-design.md](open-world-design.md). Previous: [milestone-4-results.md](milestone-4-results.md). Running unattended; open decisions go to [assumptions-to-review.md](assumptions-to-review.md).

## Decisions (self-grilled 2026-12-10)

| # | Decision |
|---|---|
| Away raids: who | A stored chunk is an "outpost" when it holds at least one building of the player faction. Only outposts roll. Chunks that stayed loaded (in any window) never roll. |
| Away raids: when | Resolved on paper inside catch-up, right after `CatchUp.Apply` on a restored chunk, using the same `elapsed`. Whole days only: `days = elapsed / 60000`; raid chance `1 - (1 - 0.04)^days` (4% per day, ~33% after 10 days, ~70% after 30). One raid at most per reload. The roll is seeded from the chunk address and `UnloadTick`, so a reload is deterministic. |
| Away raids: outcome | Each player building in the chunk: 50% chance to lose 20–120% of its max HP; at 0 HP it is destroyed with `DestroyMode.KillFinalize` (vanilla rubble/leavings). Each haulable item stack (not pawns, not buildings, not corpses): 50% chance to be stolen (destroyed). Pawns are untouched (player pawns are never stored; animals and visitors skip). |
| Away raids: report | One `NegativeEvent` letter per reload batch (a recycle, a window generate, a fast travel): "While you were away, raiders hit N outposts", listing chunk, faction-free summary, buildings damaged/destroyed, items stolen. Pending reports flush on the next window-manager pass (≤30 ticks). |
| Loaders: thing | `OpenWorld_ChunkLoader`, a 1×1 buildable (Misc tab, 100 steel + 4 components, no power, research-free). Player-owned and spawned = active. |
| Loaders: mechanism | A loader is an **anchor** of its window, like a colonist. The window manager's clustering, split, rebalance, merge and `Near` use anchors (colonists' chunks + loader chunks) instead of colonists only. So a loader 6+ chunks from every colonist splits off into its own **groupless window** (the existing `Split`, with no pawns to move), which keeps its 15×15 chunks loaded and ticking. Colonists walking back merge it again (existing merge rule, anchors on both sides). A window with no anchors (loader destroyed or deconstructed) closes: its chunks evacuate to a covering window or the store, and its map is removed. The start map never closes. |
| Loaders: fast travel | Before `Relocate`, loader anchors in the travelling window split off into their own window first, so fast travel doesn't store a loaded loader. |
| Loaders: cost | A loader window is a whole 750² map (the design's "at a performance cost"). Measure TPS and memory with and without one. No cap. |
| Tests | New modes `away` and `loader` (below). Existing suite must stay green. Self-tests other than `away` keep away raids on; only `catchup` turns them off, since it asserts exact catch-up numbers. |

### `away` self-test

1. An outpost chunk 2 chunks east: walls, a battery and a few other player buildings, 10 steel stacks. A control chunk with only unowned buildings and items.
2. Recycle east until both are stored; push their `UnloadTick` back 30 days; force the raid chance to 1.
3. Recycle back: exactly one letter listing the outpost (not the control); some buildings damaged or destroyed and some steel gone, matching the letter's numbers; the control chunk's contents unchanged by the raid (catch-up only).
4. Same seed → same outcome: a second identical fixture reloaded with the same address/tick gives the same counts (or re-run on a captured copy).
5. Zero elapsed and under one day: no raid, no letter.
6. Chance at default 4%/day: the report is deterministic per seed (log the roll).
7. Perf: raid resolution ms per chunk.

### `loader` self-test

1. Build a loader at the start chunk centre. Colonists stay near: still one window.
2. Teleport the colonists 6 chunks east: the loader splits into a groupless window owning the loader chunk; invariant holds; the main window recycles away.
3. Time passes: a rotting meat stack next to the loader advances (the chunk ticks); the loader chunk is not in the store.
4. Perf: TPS and memory with 2 windows vs 1.
5. Save/load: both windows, the loader and ownership survive.
6. Teleport colonists back next to the loader: the loader window merges into the main one.
7. Debug-relocate the main window 20 chunks east: the loader splits off first and stays loaded.
8. Destroy the loader: its window closes, the loader chunk is stored, invariant holds, one window.

## Stages

1. **Implementation, in parallel** (Codex Sol, worktrees). A: away raids + `away` mode. B: loaders + `loader` mode. *Check:* each builds; each mode passes in game (orchestrator).
2. **Integration**: merge both, build, run `away` and `loader` on several worlds.
3. **Acceptance**: full suite on TemperateForest, Codex review delegate on the milestone diff, results doc, stacked PR, final summary.

## Progress

- 2026-12-10: Plan written; M5 assumptions logged.
- 2026-12-10: Delegated A (away raids + `away` mode) and B (loaders + `loader` mode) to Codex gpt-6.1-sol medium in separate worktrees; suite runner copied to `maintenance/2026-12-10/run-all.sh` with the new modes.
- 2026-12-10: A merged (`86a9984`). First `away` run 36/1: the replay check failed because `Destroy(KillFinalize)` spends the seeded Rand on leavings; all raid decisions are now drawn before any change. Rerun 37/0, 0 errors, ~17–20 ms per outpost (`maintenance/2026-12-10/m5-away/run2`).
- 2026-12-10: B merged (`6f06799`). `loader` 46/1 then 47/0; the flaky fail was a fixture refog (`ClearFixture` after the colonists' unfog), now unfogged.
- 2026-12-10: Loader perf first read 2 windows 184 TPS (16 ms/tick) vs 517 for one. A probe (removed) traced it to plant long ticks: ~30% of generated wild plants were dying, each death ~2.5 ms of whole-map list removal. Root cause from Milestone 1: `ChunkGenerator` ignored vanilla's `WildTerrainTags`/`terrainBlacklist` (Odyssey water plants on soil) and Biotech's polluted-only plants. Filtered as vanilla `CanEverPlantAt`; now zero dying plants and 2 windows 448 TPS (2.1 ms/tick) vs 573, +3.0 GB private memory (`maintenance/2026-12-10/m5-loader/probe6`).
- 2026-12-10: Codex review delegate started on `8affe45..HEAD`; full suite running on `aa139ce` (`maintenance/2026-12-10/m5-final`).
- 2026-12-10: Review (4 findings) fixed in source, pending deploy after the suite: casket occupants are never hurt by a raid (the casket keeps 1 HP); pending raid reports are saved; recentring and recycle guards count loaders, so a loader chained to the group is never recycled away; fast travel collects travellers before splitting loaders off (new check: an animal beside the loader travels).
- 2026-12-10: Suite on `aa139ce` (pre-review): away 37/0, loader 47/0, travel 44/0, windows 29/0, recycle 10/0, catchup 44/0, chunks 252/0, seam 31/0, gen 249/0, player 131/0, all 0 errors. Rerunning on the review-fix build (`maintenance/2026-12-10/m5-final2`).
- 2026-12-10: Suite on the review-fix build: away 37/0, loader 48/0, travel 44/0, recycle 10/0, catchup 44/0, seam 31/0, gen 249/0, player 126/0. `chunks` 218/2 (walk driver stalled on this world: too few recycles, straggler walk; known variance). `windows` 26/3: a settlement pawn's hauled corpse landed in a slot just made foreign; `Pawn.DeSpawn` stops the job and drops it after capture. `UnloadMany` now stops jobs of every non-player pawn in the leaving cells first. One `travel` relocate home took 123 s; relocate now logs phase laps. Rerunning travel/windows/chunks (`maintenance/2026-12-10/m5-rerun`).
- 2026-12-10: Rerun with the broad job stop: windows 29/0, but chunks 274/2 (38 red errors, a non-empty reused slot) and travel 43/1 (settlement differed after restore). Reverted it; instead `UnloadMany` sweeps the leaving cells after the batched despawn and moves anything a despawning pawn dropped into that cell's snapshot. Relocate laps show the 14 s trip home is chunk generation (12.5 s). Rerunning travel/windows/chunks (`m5-rerun2`).
- 2026-12-10: `m5-rerun2`: travel 44/0, windows 29/0, chunks 268/0, 0 errors. Running the other seven modes on this build (`m5-final3`).
- 2026-12-10: `m5-final3`: away 37/0, loader 48/0, recycle 10/0, catchup 44/0, seam 31/0, gen 249/0, player 122/0, all 0 errors. With `m5-rerun2`, every mode passes on `7179059`. Results: `docs/milestone-5-results.md`; final summary: `docs/final-summary.md`.
- 2026-12-10: Cleaned superseded runs (`m5-final`, `m5-final2`, `m5-rerun`, early loader runs and probes); kept `m5-final3`, `m5-rerun2`, `m5-away/run2`, `m5-loader/probe6` and the suite `.txt` summaries.
- 2026-12-10: PR #7 opened on `t3/milestone-4`. Milestone 5 done.
