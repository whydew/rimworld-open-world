# Milestone 2: catch-up math — task log

Branch `t3/milestone-2`, stacked on `t3/milestone-1` (PR #3). Design: [open-world-design.md](open-world-design.md). Previous: [milestone-1-results.md](milestone-1-results.md). Running unattended; open decisions go to [assumptions-to-review.md](assumptions-to-review.md).

## Decisions (self-grilled 2026-12-10)

| # | Decision |
|---|---|
| Recycle budget | Measure first: a `recycle` self-test mode forces recycles without walking and logs per-call despawn costs. Fix the largest vanilla costs by batching (same pattern as `BatchRemoval`), not by spreading one recycle over frames (frame-spreading leaves half-loaded slots the group can walk into). |
| Catch-up scope | v1 only: summarized, deterministic, one pass at `Restore`, using elapsed = now − `UnloadTick`. Candidates (pending research): plant growth/age, item rot, outdoor deterioration, wild animal needs/age, fuel, batteries, snow. No events (Milestone 5). |
| Catch-up timing | Applied when a snapshot is restored into a window, before its things spawn where a map isn't needed, after where it is. Time outside a window uses the tile's seasonal average temperature, not a simulation. |
| Test | New `catchup` self-test mode: build a fixture chunk (young crops, raw food outside/inside, a fuelled torch, a battery, a hungry animal), unload it, advance the clock by N days without walking (by setting `UnloadTick` back or ticking), reload, and check each value against the formula. Snapshot round trip stays exact when elapsed = 0. |

## Stages

1. **Recycle budget.** Profile despawn per vanilla call; batch the top costs. *Check:* `chunks` 0 fails (avg ≤ 1 s) and a `[OWTEST] perf` line with µs/thing before vs after.
2. **Catch-up research** (Gemini): vanilla members to advance each system by N ticks. Output `docs/research/catch-up.md`.
3. **Catch-up implementation** (Codex Sol): `Source/CatchUp.cs`, called from `Window.Recycle` after the region rebuild, plus `catchup` self-test mode.
4. **Acceptance.** Full suite (`seam`, `gen`, `player`, `chunks`, `catchup`, `recycle`), results doc, stacked PR.

## Progress

- 2026-12-10: Plan written; catch-up research delegated to Gemini (`docs/research/catch-up.md`); profiling recycle despawn myself (`maintenance/2026-12-10/m2-recycle/`).
- 2026-12-10: Stage 1: profiled despawn (temporary Harmony timer, `maintenance/2026-12-10/m2-recycle/run1-8`). Vanilla `DeSpawn` was only ~200 ms; the cost was `BatchRemoval` scanning ~1.9 M whole-map list entries 17 times per recycle. One batched pass per strip plus def/group filtering: dense-forest `recycle` mean 1,074 → 470 ms (unload 165 ms). Commit `8115599`; full `chunks` run on TemperateForest in progress.
- 2026-12-10: Research landed (`docs/research/catch-up.md`). Stage 3 delegated to Codex Sol (medium): `Source/CatchUp.cs`, a post-rebuild hook in `Window.Recycle`, the temperature-cache reset in `ClearCell`, and a `catchup` self-test mode.
- 2026-12-10: Implemented post-rebuild stored-chunk catch-up in `Source/CatchUp.cs`, recycle timing/cache reset, and the paused `catchup` fixture mode; `chunks` disables catch-up for frozen-storage checks. Verified vanilla members with ilspycmd and built Release with `DeployDir=none` (0 warnings/errors); in-game acceptance remains with the orchestrator, with offline evidence under `maintenance/2026-12-10/m2-catchup/`.
- 2026-12-10: Verified in game: `chunks` 291/0 on TemperateForest (recycle avg 447 ms, 0 errors); `catchup` 44/0 (catch-up 33 ms per chunk). Crops now start at growth 0.01 so the growth check can't pass by saturating at 1.0. Evidence: `maintenance/2026-12-10/m2-recycle/chunks`, `maintenance/2026-12-10/m2-catchup/run2`.
- 2026-12-10: Codex review: fixed 5 catch-up findings in `Source/CatchUp.cs` (room temperature only for rooms wholly in the chunk; lifespan overshoot deals vanilla 0.005 HP/tick instead of instant death; blighted plants still age; gaps ≥ 1 year sample one whole year; corpse apparel deteriorates). Batch removal reviewed as matching vanilla.
- 2026-12-10: Suite 1 (pre-review build) passed all six modes with 0 errors. A rerun of `recycle` hit a pre-existing torus gap: `Room.BorderCells` returned unwrapped cells for a generated room on the x seam (`AutoBuildRoofAreaSetter` red error). Fixed with a wrapping postfix in `Source/CylinderNeighbours.cs`, plus a `recycle` check; `recycle` 10/0 and `seam` 31/0. Final suite rerun next.
- 2026-12-10: Final suite on `f6242d7`: recycle 10/0, catchup 44/0, chunks 275/0 (mean 466 ms), seam 31/0, player 127/0, 0 red errors. `gen` 248/1: the 1% fogged-open-ground threshold tripped on a world with sealed rock pockets; the check now requires zero fogged cells reachable from the start (two reruns 249/0). Results: `docs/milestone-2-results.md`.
- 2026-12-10: PR #4 opened (stacked on #3); Milestone 3 thread launched on `t3/milestone-3`. Kept evidence: `maintenance/2026-12-10/m2-final/`, `m2-recycle/chunks/`, `m2-catchup/run2/`; profiling runs deleted.
