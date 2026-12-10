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
3. **Catch-up implementation** (Codex Sol): `Source/CatchUp.cs`, called from `ChunkSnapshot.Restore`, plus `catchup` self-test mode.
4. **Acceptance.** Full suite (`seam`, `gen`, `player`, `chunks`, `catchup`, `recycle`), results doc, stacked PR.

## Progress

- 2026-12-10: Implemented post-rebuild stored-chunk catch-up in `Source/CatchUp.cs`, recycle timing/cache reset, and the paused `catchup` fixture mode; `chunks` disables catch-up for frozen-storage checks. Verified vanilla members with ilspycmd and built Release with `DeployDir=none` (0 warnings/errors); in-game acceptance remains with the orchestrator, with offline evidence under `maintenance/2026-12-10/m2-catchup/`.

- 2026-12-10: Plan written; catch-up research delegated to Gemini (`docs/research/catch-up.md`); profiling recycle despawn myself (`maintenance/2026-12-10/m2-recycle/`).
