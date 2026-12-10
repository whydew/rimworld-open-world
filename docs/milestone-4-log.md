# Milestone 4: settlements and fast travel — task log

Branch `t3/milestone-4`, stacked on `t3/milestone-3` (PR #5). Design: [open-world-design.md](open-world-design.md). Previous: [milestone-3-results.md](milestone-3-results.md). Running unattended; open decisions go to [assumptions-to-review.md](assumptions-to-review.md).

## Decisions (self-grilled 2026-12-10)

| # | Decision |
|---|---|
| Settlements | Every non-player `Settlement` world object is a destination. The chunk that holds its tile centre gets a vanilla BaseGen `settlement` (34–38 cells, the settlement's faction, pawns and a defend lord) when that chunk first generates, inside `ChunkGenerator.Generate`, so recycles, splits and fast travel all place it. The world object stays as the globe marker. |
| Landmarks | Every `Find.World.landmarks` entry is a destination at its tile's chunk. No landmark content (tile mutators) is generated in v1. |
| Lords | Settlement pawns lose their lord when their chunk unloads (M3 rule). When the settlement chunk is restored, its faction's lordless humanlikes get a new `LordJob_DefendBase` at the base centre. |
| Discovery | A destination is discovered when a colonist of any window comes within 1 chunk of its chunk (Chebyshev, x wraps), checked every 30 ticks by the window manager. The start chunk is a "Landing site" destination, discovered from the start. Discovery is saved and shown with a message. |
| Fast travel | A gizmo on colonists in a window lists discovered destinations. It moves the **whole group** of that window (player-faction pawns including animals, plus prisoners): no stragglers; to leave someone behind, walk apart first so they split off. It is instant and free, but refused while hostiles threaten the map, while a traveller carries a pawn, or when the group is already within 1 chunk of the destination. |
| Relocate | Fast travel relocates the source window: despawn travellers, evacuate every owned chunk (to another window covering it, else to `ChunkStore`, as in a merge), regenerate the window centred on the arrival chunk (store, generator, or foreign if another window owns it), and spawn the travellers near the arrival chunk centre. The arrival chunk is the destination chunk, or for a settlement the chunk south of it (north near the south pole). If another window owns the arrival chunk, it is handed over first. The normal rebalance and merge then sort out any overlap; the newer window still merges into the older, so the start map survives. The map's parent tile stays put. |
| Overlay | One world draw layer: explored chunks (loaded or stored) tint their tiles, each window's 15×15 range is tinted, each group gets a marker, and discovered destinations get a ring. Rebuilt when exploration, windows or discovery change. |
| Tests | New `travel` self-test mode (below). Existing suite must stay green. |

### `travel` self-test

1. Destinations list holds every non-player settlement and landmark, plus a discovered Landing site; fast travel offers only discovered ones.
2. A marked stockpile + steel at home. Debug-relocate the window to 3 chunks south of the nearest settlement: the settlement chunk is generated in the window with faction buildings and faction pawns with a lord; it is not discovered yet.
3. Move a colonist next to it: it becomes discovered.
4. Fast travel home: one window, all colonists home, marked chunk identical, settlement chunk stored.
5. Fast travel to the settlement: arrive in the chunk south, settlement chunk restored (buildings identical), its pawns have a defend lord again.
6. Save/load: discovery and destinations survive.
7. Split a colonist off (teleport 6 chunks), then fast travel that group home: it merges into the start map.
8. World view with the overlay: screenshot; the layer reports explored tiles, windows and discovered destinations.
9. Perf: relocate ms, settlement generation ms, TPS after travel.

## Stages

1. **Research** (Gemini): vanilla BaseGen settlement generation at runtime on a live map (outside `MapGenerator`), landmarks API, custom world draw layers in 1.7. Output `docs/research/settlements-travel.md`.
2. **Implementation** (Codex Sol): settlements in chunks, destinations + discovery, relocate + fast travel, overlay, debug actions, `travel` self-test. *Check:* build passes; `travel` passes in game.
3. **Acceptance.** Full suite on TemperateForest, review delegate, results doc, stacked PR, then launch the Milestone 5 thread.

## Progress

- 2026-12-10: Plan written.
- 2026-12-10: Research delegated to Gemini (`docs/research/settlements-travel.md`), implementation (all of stage 2) to Codex Sol medium. Suite runner copied to `maintenance/2026-12-10/run-all.sh` with `travel` added; M4 assumptions logged.
- 2026-12-10: Research landed (`docs/research/settlements-travel.md`): clear MapGenerator "UsedRects" around runtime BaseGen, avoid roof collapse/fog letters from despawned rock, flush regions and power nets, register the overlay on the Surface planet layer; forwarded to Codex.

- 2026-12-10: Implemented saved destinations/discovery, scoped runtime BaseGen settlements and defend-lord restoration, shared evacuation/relocation, fast-travel commands and a surface world draw layer. Vanilla decompiles are under `maintenance/2026-12-10/m4-implementation/`; travel harness and final build checks follow.

- 2026-12-10: Added `travel` mode (nine milestone steps, ownership/fog/regions/jobs, exact saved hashes, player-animal and drafted-state checks). Incorporated researched runtime hazards: isolate `UsedRects`, suppress collapse/reveal side effects, clear natural base roofs, refresh power, and exclude Empire shuttle pads; `dotnet build -c Release -p:DeployDir=none` passes with 0 warnings/errors. In-game execution is reserved for the orchestrator.
- 2026-12-10: First in-game `travel` run: 44/0, 0 red errors (`maintenance/2026-12-10/m4-travel/run1`). The overlay drew nothing (texture material without vertex colours); switched to vanilla's `VertexColorTransparent` + vertex colours, now visible (run2). Fast-travel camera jumps now cut instead of panning. Relocate 1.7–3.4 s (8.4 s into unexplored land), settlement 0.5–3 s, 560 TPS after travel.
- 2026-12-10: Codex review: 4 findings, all fixed: travel refused while a colonist is inside a building (casket) and the wrap edge lifts before collecting travellers; arrival cells lie in one outdoor district; destinations reconcile hourly with the world (destroyed/new settlements, removed landmarks); settlement loot stays in its chunk (vanilla's whole-map fallback dropped).
- 2026-12-10: Suite 1 (pre-review build): travel 44/0, recycle 10/0, catchup 44/0. `windows` 28/1: Odyssey's `WaterBodyTracker` threw on a recycle after save/load (a body whose count outlived its cells; `First()` in `RemoveCellFromExistingBody`). Added a guard that drops such a body (logged); root cause in the tracker not found.
- 2026-12-10: Suite 1 also: chunks 203/1 (straggler walk ended in 2 s with no walk orders; world variance in the pre-existing walk driver), seam 31/0, gen 248/1 (determinism hash; no settlement in that run), player 129/0. Final suite on the review-fix build running (`maintenance/2026-12-10/m4-final`).
- 2026-12-10: Final suite: windows 29/0, recycle 10/0, catchup 44/0, chunks 244/0, seam 31/0, gen 249/0, player 130/0, all 0 errors. `travel` 37/7: a hostile base 7 chunks away blocked fast travel home (map-wide threat check), and a relocate took 428 s (arrival search called `Room.PsychologicallyOutdoors` per cell, which walks a roofed room). Now only active threats within 100 cells block travel, and outdoor-ness is judged once per district; rerunning `travel`.
- 2026-12-10: `travel` rerun on the fixed build: 44/0, 0 errors (fourth world). Results: `docs/milestone-4-results.md`; evidence in `maintenance/2026-12-10/m4-final`; superseded runs cleaned.
- 2026-12-10: Stacked PR #6 opened on `t3/milestone-3`; Milestone 5 thread launched on `t3/milestone-5` (stacked on this branch).
