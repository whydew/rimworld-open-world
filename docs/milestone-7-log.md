# Milestone 7: seamless loading — task log

Branch `t3/milestone-7`, stacked on `t3/milestone-6` (PR #9). Design: [open-world-design.md](open-world-design.md) item 7. Running unattended; open decisions go to [assumptions-to-review.md](assumptions-to-review.md).

## Progress

- 2026-12-10: Profiled a split in game (`windows`, temporary Harmony timers, `maintenance/2026-12-10/m7-profile`). Of 8.5 s: `MapDrawer.RegenerateEverythingNow` 5.3 s (all 1,936 mesh sections), content generation 1.2 s, handover 1.1 s, `RebuildAllRegionsAndRooms` 0.3 s, `ConstructComponents` 0.13 s. `DeinitAndRemoveMap` of an emptied window is 0.26 s. Vanilla already regenerates dirty sections lazily when they come into view.
- 2026-12-10: Profiled settlement generation (`travel`): BaseGen 3.8 s over ~40 symbols, the worst single symbols `cultivatedPlants` 631 ms and several `clear` 300–410 ms (destroying the generated forest one thing at a time on a 750² map); pawn generation is only 40 ms. Plan: slice BaseGen per symbol and keep wild plants out of the settlement rect.
- 2026-12-10: Phase A (job runner, per-frame hitch measure, per-slot wrap edge, sliced recycle) delegated to Codex gpt-6.1-sol medium; brief `maintenance/2026-12-10/m7-brief-A.md`.
- 2026-12-10: Phase A implements the FIFO 6 ms loading runner, per-operation hitch attribution, per-slot wrap-edge stashes, and chunk-stepped recycles with pending void slots and save flushing. Both projects build cleanly; PowerShell comparison boundary checks pass; in-game acceptance remains with the orchestrator (no game launched).
- 2026-12-10: Checked edge-slot geometry over 1,024 cardinal transitions (including negative origins); every completed transition covers exactly 1,499 distinct edge cells. Added rollback when an anchor enters a leaving chunk before origin movement; verify this race, per-step regions/fog and save-mid-job in game.
- 2026-12-10: Phase A in game (`recycle`, `maintenance/2026-12-10/m7-a1`): correct, but the origin-move step lifted and resealed a whole edge line (390–455 ms). Now one edge slot per step: 46 steps per recycle, worst step 135–163 ms, hitch worst frame 173 ms (PASS vs 351), 15/0 (`m7-a3`). The "average ≤ 1000 ms" checks are now info lines (the work is spread over frames).
