# Milestone 1: one window, one group — task log

Branch `t3/milestone-1`, stacked on `t3/milestone-0-cylinder` (PRs #1, #2). Design: [open-world-design.md](open-world-design.md). Milestone 0: [milestone-0-results.md](milestone-0-results.md).

## Decisions (grilled 2026-12-09)

| # | Decision |
|---|---|
| Window | 750² `Map`, 15×15 chunk slots, **torus**: local wraps in x and z. Wrap edge = one wall column + one wall row on the far side from the group. |
| Ownership | A table global chunk (cx, cz) → slot. The window is one contiguous 15×15 block that holds every player pawn (colonists, slaves, prisoners); when they spread too far it stops moving and says so. Splitting is Milestone 3. |
| Global grid | Cylinder: cx wraps around the planet, cz ends at the poles. Equirectangular; `CellsPerTile` tunable, default 250 (5×5 chunks). Chunks past ±85° (tunable) are impassable rock under ice. |
| Generation | Our own deterministic generator from vanilla data, keyed by chunk address + world seed, noise in global coordinates (no chunk seams), dithered tile borders. Terrain, mountains, rock types, plants, rivers, roads, wild animals. No ruins/structures (later). |
| Start | Our `MapGeneratorDef` makes the 750² start window from chunks, centred on the start tile; vanilla's player-start step and scenario parts place the colonists. |
| Snapshot | Terrain (incl. foundation/temp layers), roof, snow, fog, all things except player pawns (frozen: buildings, items, plants, filth, corpses, wild/enemy/tamed animals), designations, zone/area cells, unload tick. Not gas, fire, motes, temperature, jobs, reservations. Stored in a `GameComponent` in the `.rws`: grids compressed base64, things via `Scribe_Deep`. Unload despawns without destroying. |
| Catch-up | None (Milestone 2). A chunk comes back exactly as left. |
| Caravans | Form Caravan gizmo/button and world-map travel removed; no exit via the map edge. Edge-arriving raids stay vanilla (known gap). |
| Follow-cam | Toggle: camera stays on the selected pawn. |
| Spike code | `Ring.cs` deleted, `walk`/`seam` self-tests rewritten for the new window, no Milestone 0 save migration, perf at 750² only. |

## Stages

Each stage ends with a self-test run in the game (`Tools/selftest.ps1`), zero new red errors in `Player.log`, a commit, and a log entry here.

1. **Torus.** Add z to every Option C patch: connectivity, the `PathFinderJob` transpiler, region seam links (x and z seams), region dirtying, tweener, the CylinderNeighbours transpiler list, ghost drawing (x, z, corner = up to 3 passes), camera clamp, mouse cell. Wrap width/height become per-map state (fixes "one global width"). *Check:* `seam` mode passes in x, z and at the corner; `walk` walks north and diagonally across both seams. Perf line for the ghost passes (FPS with view on the corner).
2. **Global grid + tile lookup.** `GlobalGrid`: chunk ↔ lat/long ↔ world tile (a raster lookup built once at world load), slot table, poles. *Check:* `[OWTEST]` lines sampling chunk → tile → biome at known tiles; wrap at cx = circumference.
3. **Generator + start map.** `ChunkGenerator` and the start `MapGeneratorDef`. *Check:* new game starts in a 750² window; each chunk's terrain matches its tile's biome; screenshot of a tile border with no chunk seams; perf: ms per chunk, start time.
4. **Window + snapshots.** Replaces `Ring.cs`: recycle in all four directions, unload to snapshot / load from snapshot or generate, straggler rule, no vanilla destroy side effects. *Check:* `chunks` mode — mark a chunk (wall, item stack, wild animal, designation), walk away until it unloads, walk back, hashes match; recycle ≤ 1 s at 750²; perf lines (snapshot ms, recycle ms, TPS, memory).
5. **Save/load.** Window ownership table + snapshots through the save. *Check:* save → load → hashes of the loaded window and stored snapshots match; KB per snapshot.
6. **Caravans off + follow-cam.** *Check:* no Form Caravan gizmo/button; camera within N cells of the pawn after a walk (screenshot).
7. **Acceptance.** All modes (`walk`, `seam`, `chunks`) pass together; results doc; stacked PR on `t3/milestone-0-cylinder`.

## Delegation

- **Research (Gemini `gemini-4-hydrogen`), before stages 3–5:**
  - a. Vanilla gen data and steps: `BiomeDef` terrain/plant/animal fields, `GenStep_ElevationFertility`, `GenStep_Terrain`, `GenStep_RocksFromGrid`, rivers/roads, `WildAnimalSpawner`, world tile fields.
  - b. Saving: `MapFileCompressor` and grid `ExposeData`, scribing despawned things and pawns outside a map (`WorldPawns` GC, cross-references), how load resolves references.
  - Output goes to `docs/research/`, each claim checked against `ilspycmd`.
- **Code (Codex `gpt-6.1-sol`, medium):** one stage per delegate with named file ownership.
  - Stages 1 and 2–3 can run in parallel in separate worktrees: stage 1 owns `Cylinder*.cs` and the `seam`/`walk` test code; stages 2–3 own new `GlobalGrid.cs`, `ChunkGenerator.cs` and the defs.
  - Stages 4–6 run in sequence.
  - Delegates build but don't drive the game. I integrate, run every in-game check and commit.

## Progress

- 2026-12-09: Implemented stage 6 in `Caravans.cs`, `FollowCam.cs` and `SelfTestPlayer.cs`: caravan/form/reform/travel controls and window exits blocked; wrapped selected-pawn follow toggle and x/z seam checks added. Deployment-disabled Release build passes; game acceptance remains with the orchestrator (`player`, scratch: `maintenance/2026-12-09/m1-player/`).

- 2026-12-09: Implemented stages 2–3: cached global tile lookup, deterministic chunk terrain/content, saved window ownership, the four-step start generator and additive `gen` self-tests. Release build (`-p:DeployDir=none`) and XML checks pass; orchestrator must deploy root `Defs/` alongside the assembly and run `gen` (evidence: `maintenance/2026-12-09/m1-gen/`).

- 2026-12-09: Grilled scope and wrote this plan. Waiting for the user's OK.
- 2026-12-09: Plan approved. Delegated research (Gemini, `docs/research/`) and stage 1 torus (Codex Sol, `Cylinder*.cs` + self-tests), each in its own worktree; stages 2–3 start once the generation research lands.
- 2026-12-09: Implemented stage 1 torus coverage in `Source/Cylinder*.cs`, with x/z/corner movement, room and dirtying probes plus twin neighbour-system tests in `Source/SelfTest.cs`. Deployment-disabled Release build is clean and all 27 Harmony targets install against local vanilla; in-game `seam`/`walk` acceptance remains with the orchestrator (scratch evidence: `maintenance/2026-12-09/m1-torus/`).
- 2026-12-09: Stage 1 verified in game: `seam` 31/0 (twice, 0 errors; corner draw 237–239 FPS with 3 ghost passes), `walk` 87/0 (recycle avg 182 ms). Fixed a flaky gas probe (one vanilla release never reaches the 4th shuffled direction). Evidence: `maintenance/2026-12-09/m1-torus/`.
- 2026-12-09: Stages 2–3 verified in game: `gen` 249/0 on two fresh worlds (0 errors). Fixes during integration: Defs now deploy; flood fills/fog reveal wrap the torus (`FloodFiller.FloodFill`, `FloodFillerFog.FloodUnfog` added to the transpiler list; the start had left everything past the map seam fogged); pawn generation no longer perturbs a chunk's RNG (one world failed determinism); the tile-border screenshot is taken near the start. Perf varies with biome: AridShrubland 1.0–1.6 ms/tick, TemperateForest 2.3 ms/tick, one unlogged dense biome 9.45 ms/tick at 1,680 things/chunk; start-map gen 5–20 s. Evidence: `maintenance/2026-12-09/m1-gen/`.
- 2026-12-09: Stage 6 verified in game: `player` 132/0, 0 errors (no caravan gizmos/dialogs/exits; follow-cam keeps distance 0.00 across the x and z seams; off/no-selection leaves the camera still). The start-generator gate now exempts only `seam`/`walk`/`perf`. Evidence: `maintenance/2026-12-09/m1-player/run/`.
- 2026-12-09: Implemented stages 4–5 in `Source/Window.cs`/`Source/ChunkStore.cs`: four-direction window recycling, frozen deep-scribed snapshots, reversible wrap-edge stashing, and `chunks` save/load regression mode; removed the Ring spike and `walk`/`perf` modes. Deployment-disabled Release build and all eight new Harmony patch classes pass offline checks; in-game acceptance remains with the orchestrator (evidence and known gaps: `maintenance/2026-12-09/m1-snapshots/`).
- 2026-12-10: Stages 4–5 integrated and the full suite run: `seam` 31/0, `gen` 249/0, `player` 123/0, `chunks` 258/1 (0 errors). The one fail is the 1 s average recycle budget on a dense forest (1.07 s; medium worlds 0.67 s), which is accepted and logged. Integration fixes: window hysteresis, batched draw-list removal, plants spawned as `respawningAfterLoad`, a reachable walk driver, and colonist keep-alive in the tests. Results: `docs/milestone-1-results.md`.
