# Milestone 9: world fidelity — task log

Branch `t3/milestone-9`, stacked on `t3/milestone-8` (PR #11). Design: [open-world-design.md](open-world-design.md) item 9. Running unattended; open decisions go to [assumptions-to-review.md](assumptions-to-review.md).

## Progress

- 2026-12-11: Design. Climate: vanilla reads all climate from `map.Tile`, so each window's world object moves to the tile under the window centre (`TileAtChunk(Center)`, via `FreeTile`); fixed windows follow their loader cluster centre. Landmarks: a tile is 5 chunks wide, so a landmark's 5×5-chunk area (250², vanilla's map size) is built as a unit on a hidden scratch map when any of its chunks first generates: our generator plus the landmark's mutator hooks in vanilla order, then stored as snapshots. Brief: `maintenance/2026-12-11/m9/brief-A.md`.
- 2026-12-11: Codex implemented brief A (d1c67b3; `maintenance/2026-12-11/m9/result-A.md`). First `fidelity` run (`m9-a1`): climate and two landmark builds pass; the walk ran on an ice sheet (unreachable) and a 821 ms relocate step failed the budget.
- 2026-12-11: The slow step was Odyssey's `WaterBodyTracker.RemoveCellFromExistingBody` rescanning all freed dictionary slots for each removed root cell while an ocean window closed (172→833 ms per chunk). On window maps the patched method now moves the root to a neighbour. Test walks from the temperate start and prefers a lake landmark. `m9-a4`: 404/0, hitch 236 ms PASS, Vexavas Lake built with 15.5k water cells.
- 2026-12-11: Suite without `chunks` (`m9-final`): all 11 modes pass with zero errors and inside the hitch budget (worst 271 ms, player). Same-session M8 rebuild (`m8-today`): loader 757 tps / 0.95 ms, recycle 670 / 1.33; M9 726 / 1.05 and 664 / 1.29. Results in `docs/milestone-9-results.md`.
- 2026-12-11: PR #12 (base t3/milestone-8). Launched the Milestone 10 thread (worktree from t3/milestone-9).
- 2026-12-11: The suite's `baseline` mode rewrites `Tools/perf-baseline-TemperateForest.txt`, so `m9-final`'s later modes compared against today's baseline (686 tps, run worst 357 ms); every hitch (≤ 271 ms) passes either budget. The committed file (813 tps, 351 ms) was restored; run `baseline` last or restore the file after a suite.
