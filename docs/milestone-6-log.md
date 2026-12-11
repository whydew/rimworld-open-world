# Milestone 6: vanilla baseline test — task log

Branch `t3/milestone-6`, stacked on `t3/overnight-assumptions-questions` (PR #8). Design: [open-world-design.md](open-world-design.md) item 6. Running unattended; open decisions go to [assumptions-to-review.md](assumptions-to-review.md).

## Decisions (self-grilled 2026-12-10)

| # | Decision |
|---|---|
| Driver | A tiny measurement-only mod, `matt.openworld.baseline` (`Baseline/`), with **no Harmony, no patches and no defs**. It is the only non-official mod loaded. Vanilla's `-quicktest` hardcodes a 250² map and a random seed, and changing that needs a patch, so the baseline starts the game itself from the main menu the way the vanilla "new colony" pages do (set up `Current.Game`, then a `"Play"` long event). Its per-frame hook is a `GameComponent` (vanilla creates one for every subclass, no def). Dev-mode/log timing alone can't give TPS, frame time or save/load numbers, so this is the most faithful way. |
| Same world | Shared `QuickStart.Setup(size, seed, biome)` replaces `Root_Play.SetupForQuickTestPlay` for the mod's self-tests (Harmony prefix) and starts the baseline: Crashlanded, Cassandra Rough, 30% coverage, fixed seed `openworld`, first settleable tile of the biome, 750². `Tools/selftest.ps1` defaults to `-Biome TemperateForest -Seed openworld`. Same official DLCs in both. |
| Same measurement | Shared `PerfProbe` (source-linked into both assemblies) runs at the end of every mode: 10 s at 1× (fps, worst frame), 10 s at Ultrafast (TPS, ms/tick), memory after GC, save (MB, s), load (s). One line: `[OWTEST] perf summary mode=…`. It also tracks the worst frame of the whole run outside long events. No incidents in either (the mod skips `StorytellerTick`; the baseline clears the storyteller comps and queue). |
| Comparison | The `baseline` run writes its summary line to `Tools/perf-baseline-<Biome>.txt` (committed). Every other run's script prints `[OWTEST] perf vs baseline` lines (value, baseline, ratio) and writes them to `-OutDir`. |

## Progress
- 2026-12-10: Decisions logged; assumptions rows added; implementation delegated to Codex gpt-6.1-sol medium (shared checkout). Orchestrator runs all in-game tests.

- Implementation: read the decisions and runner; verified long-event, GameComponent, IncidentQueue and log APIs against 1.7.5005. Added shared QuickStart and PerfProbe (Source/Perf/); no game launched.
- 2026-12-10: Chain extended to Milestone 12 (logo/banner by gpt-6.1-sol, README by Opus; M12 updates final-summary). Rebase onto 83c2df1 after the Codex delegate commits.
- Implementation: baseline project, shared trailing summary and harness comparison are complete. Source/ and Baseline/ Release builds both passed with 0 warnings/0 errors; PowerShell parser plus fake-log checks passed (maintenance/2026-12-10/m6/powershell-verification.txt). Existing Assemblies/ ignore covers baseline outputs; in-game acceptance remains with the orchestrator.
- 2026-12-10: Rebased onto 83c2df1. `baseline` passes in game (maintenance/2026-12-10/m6-try1): TemperateForest/openworld 750², tps 741, 1.15 ms/tick, worst frame 138 ms (run 271), private 6.6 GB, save 113 MB/2.2 s, load 63.5 s; zero errors, no Harmony loaded.
- 2026-12-10: Codex review: 3 findings, all fixed: baseline comparison requires matching biome/seed/size; probe sets a fixed camera (map centre, zoom 30) and settles 2 s before sampling; the baseline file is only replaced by a clean, fresh run. Rerun baseline (m6-try2): worst frame 18 ms (was 138, the camera jump), tps 813, load 64 s (vanilla's own load is 60 s to LoadedGame).
- 2026-12-10: Suite m6-final: 10/11 pass; seam logged shutdown NREs (Cylinder kept the old game's map after the probe's reload: fixed by clearing it in MemoryUtility.ClearAllMapsAndWorld) and travel failed on a 1x1 door's rotation (vanilla redraws it each frame: test no longer compares it). Both pass in m6-fix1/m6-fix2. Final suite rerun on this build.
- 2026-12-10: Final suite m6-final2 on 1b674b3: all 10 modes pass, zero red errors; results in docs/milestone-6-results.md. Removed superseded run dirs (m6-try1, m6-final, m6-fix1/2); kept m6-final.txt, m6-try2 (baseline), m6-final2.
- 2026-12-10: PR #9 opened (base t3/overnight-assumptions-questions); Milestone 7 thread launched on t3/milestone-7 from t3/milestone-6.
