# Milestone 3: many windows — task log

Branch `t3/milestone-3`, stacked on `t3/milestone-2` (PR #4). Design: [open-world-design.md](open-world-design.md). Previous: [milestone-2-results.md](milestone-2-results.md). Running unattended; open decisions go to [assumptions-to-review.md](assumptions-to-review.md).

## Decisions (self-grilled 2026-12-10)

| # | Decision |
|---|---|
| Slot layout | Every window is a 750² map with the same layout: local cell = global cell mod 750. A chunk sits in the same slot in every window, so a handover never rebases and a pawn keeps its local cell when it changes map. |
| Ownership | Each window slot is **owned** or **foreign**. A foreign slot holds a chunk that another window owns; it is filled with impassable, fogged `OpenWorld_Void` terrain (fertility 0, so nothing grows or spawns there). Invariant: every chunk inside any window's 15×15 range is owned by exactly one of those windows, and no owned chunk is also in `ChunkStore`. |
| Why foreign slots | Two groups in one window are at most 11 chunks apart, and two disjoint 15-chunk windows need 15. So windows overlap after a split, and the overlap is shared out chunk by chunk. |
| Rebalance | Every 30 ticks, a chunk inside two windows' ranges belongs to the window whose nearest group pawn is closer (Chebyshev chunk distance, x wraps). It changes owner only when the other group is closer by 2+ chunks and the chunk holds none of the current owner's player pawns. The boundary therefore stays midway between approaching groups. |
| Handover | One primitive moves chunks between windows: lift the wrap edge in either map only if it crosses a moved chunk, capture + batched unload in the source, void the source slots, remap zone/area IDs, restore into the target, rebuild regions, put the wrap edges back. |
| Recycle | A leaving owned chunk that lies in another window's range is handed to that window (not stored). A leaving foreign slot has nothing to save. An arriving chunk owned by another window becomes a foreign slot. |
| Split | Cluster a window's group by single linkage (pawns ≤ 5 chunks apart link). If there are 2+ clusters, the smallest (tie: farthest from the window centre) moves to a new window centred on it, once per update. Its chunks come from the old window by the rebalance rule. The old "too far apart" warning stays for spreads that can't split (a chain of pawns). |
| Merge | When two groups are within 3 chunks and the newer window's group lies inside the older window's range at least 1 chunk from its edges, the newer window is absorbed: its pawns and owned chunks move to the older window (chunks outside the older range go to `ChunkStore`), and its map and world object are removed. The oldest map (the colony's start map) therefore always survives. |
| New map | A new `MapParent` world object (`OpenWorld_Window`) on the tile under the new group, and `MapGenerator.GenerateMap` with an `OpenWorld_Window` generator whose gen step fills the window from the old window, the store or the generator. |
| Zones and areas | Zone and area IDs are game-wide unique. On restore into a map that lacks the ID, the chunk joins a twin in that map (same type and label, settings copied), created on first use. On merge, store snapshots that name the absorbed map's zones/areas are rewritten to the survivor's twins. Plans are dropped across maps (logged). |
| Torus state | `Cylinder` holds a set of torus maps, all the same size. |
| Tests | New `windows` self-test mode: split by moving one colonist 6+ chunks away, walk it on so its window recycles, save/load with two windows, walk back to merge; ownership invariant after every step; a marked chunk and a stockpile zone survive both handovers; regions valid; perf (TPS, memory, split/merge/handover ms) with two windows. The `chunks` mode turns splitting off to keep its straggler check. |

## Stages

1. **Per-map state** (Codex Sol): `Cylinder` with several torus maps; foreign slots and `OpenWorld_Void`; recycle that respects other windows; the ownership invariant check; the handover primitive; zone/area twins. *Check:* the existing suite stays green (single window), plus a debug action that hands a chunk to a second window in a dev test.
2. **Multi-map research** (Gemini): vanilla pitfalls when moving pawns between maps and creating/removing maps mid-game. Output `docs/research/many-windows.md`.
3. **Split, rebalance, merge** (Codex Sol): the window manager, new maps, merge, debug actions and the `windows` self-test. *Check:* `windows` passes in game.
4. **Acceptance.** Full suite on TemperateForest, review delegate, results doc, stacked PR, then launch the Milestone 4 thread.

## Progress

- 2026-12-10: Plan written.
- 2026-12-10: Research delegated to Gemini (`docs/research/many-windows.md`); stages 1 and 3 delegated together to Codex Sol (medium) since the handover can't be proven in game without a second window. Suite runner: `maintenance/2026-12-10/run-all.sh`.
- 2026-12-10: Research landed (`docs/research/many-windows.md`): clear lords/job queues when moving pawns, one MapParent per distinct tile, switch current map before removing one; forwarded to the Codex delegate.
- 2026-12-10: Implemented per-slot ownership/void, multi-map torus membership, snapshot twins and the shared handover path; manager split/rebalance/merge is in Source/Windows.cs. Vanilla decompilation evidence is under maintenance/2026-12-10/m3-implementation/; game execution remains with the orchestrator.
- 2026-12-10: Added split/rebalance/merge and debug actions, plus distinct parent-tile selection and vanilla pawn job/lord cleanup. The windows coroutine now covers handover/twins, two-window perf/recycling, complete snapshot save/load comparisons and return/merge; build verification is ongoing (no game launched).
- 2026-12-10: Final implementation build passes with 0 warnings/errors; XML parses and git diff --check is clean. In-game acceptance is intentionally pending the orchestrator; maintenance/2026-12-10/m3-implementation/build.log and verification.txt retain the build/member audit.
- 2026-12-10: Merged the Codex implementation (`be4d452`..`070fe2b`). First in-game `windows` run: 28/1; the failures were test artifacts (fog the test clears and refogs around a teleported pawn is revealed on reload; wildlife wandering into the marked chunk). `ContentLines` now names each differing cell/thing. Runs 7–8: 29/0, 0 errors (`maintenance/2026-12-10/m3-windows/run7`, `run8`).
- 2026-12-10: Perf with two dense-forest windows: 360–435 TPS, ~10.1 GB private. A split freezes ~8.5 s (map allocation ~1 s, ~180 new chunks generated ~6 s, 45-chunk handover ~1.2 s); a merge ~1.4 s; a rebalance handover of 3–12 chunks 120–480 ms. Full suite and Codex review running.
- 2026-12-10: Codex review: 6 findings. Fixed 5: merge hands chunks to a third window still covering them; items dropped by stopped jobs during unload join their cell's snapshot (also affected plain recycles); split/merge wait while a colonist carries a pawn; unloaded pawns leave their lord; the wrap edge lifts for handovers within 5 cells of it. Deferred: aliasing after a full circumnavigation (logged).
- 2026-12-10: Suite 1 (pre-review build): windows 29/0, recycle 10/0, catchup 44/0, seam 31/0, gen 249/0, player 128/0. `chunks` 212/1 with 3 red errors: Odyssey's `WaterBodyTracker` threw on a `SetTerrain` because `RestoreGrids` wrote water terrain directly (now notified), and the straggler step teleported a colonist that wildlife had downed (now skipped with an INFO). Final suite running (`maintenance/2026-12-10/m3-final`).
- 2026-12-10: Final suite on the review-fix build: windows 29/0, recycle 10/0, catchup 44/0, chunks 292/0, seam 31/0, gen 249/0, player 121/0, all 0 red errors. Results: `docs/milestone-3-results.md`. Cleaned superseded runs.
