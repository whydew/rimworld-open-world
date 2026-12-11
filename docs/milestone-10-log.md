# Milestone 10: fuller catch-up and settings — task log

Branch `t3/milestone-10`, stacked on `t3/milestone-9` (PR #12). Design: [open-world-design.md](open-world-design.md) item 10. Running unattended; open decisions go to [assumptions-to-review.md](assumptions-to-review.md).

## Progress

- 2026-12-11: Design. Catch-up gains an expected-weather model per sample (biome weather commonalities filtered by temperature) used by deterioration and a per-cell snow simulation; wild plant regrowth via vanilla `CheckSpawnWildPlantAt` at the expected check rate; power nets wholly inside a chunk balance production, consumption and batteries; player animals eat from the chunk, then accrue malnutrition. Away raids get five mod settings. Brief: `maintenance/2026-12-11/m10/brief-A.md`; delegated to Codex `gpt-6.1-sol` (medium).
- 2026-12-11: Codex implemented brief A (97d3406; `maintenance/2026-12-11/m10/result-A.md`). First `catchup` run (`m10-a1`) failed the fed-animal check: animals ate only the gap's need and ended empty beside spare hay. Now they refill from food at hand (`m10-a2`: 263/0; `away` 250/0). Two runs differ in regrowth count (4 vs 7 plants) because vanilla's spawner reads map-wide state that differs per run; the draw order itself is seeded.
- 2026-12-11: Suite without `chunks` (`m10-final`): all 11 modes pass, zero errors, worst hitch 245 ms (player). Same-session M9 rebuild (`m9-today`): recycle 676 tps / 1.36 ms vs M10 676 / 1.38; loader 837 / 0.92 vs 781 / 0.92. Results in `docs/milestone-10-results.md`.
- 2026-12-11: PR #13 (base `t3/milestone-9`). Launched the Milestone 11 thread on a worktree from `t3/milestone-10`. Evidence kept: `maintenance/2026-12-11/m10-a1..a3`, `m10-final`, `m9-today`, `m10/` (brief, result).
