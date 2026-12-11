# Milestone 8: small loader windows — task log

Branch `t3/milestone-8`, stacked on `t3/milestone-7` (PR #10). Design: [open-world-design.md](open-world-design.md) item 8. Running unattended; open decisions go to [assumptions-to-review.md](assumptions-to-review.md).

## Progress

- 2026-12-11: Design: a loader-only window is a *fixed* window, a plain (non-torus) S×S-chunk map (S = 3 for one loader) addressed from its origin, which never recycles and has no wrap edge. All torus windows stay 750². Snapshots moving between windows rebase through global cells. Brief to Codex: `maintenance/2026-12-11/m8/brief-A.md`.
- 2026-12-11: Codex implemented the design (deff42f; `maintenance/2026-12-11/m8/result-A.md`). Build has zero warnings.
- 2026-12-11: `loader` in game (`m8-a1`): 105/0, hitch 196 ms PASS. With the loader window split off, private memory is 7,502 MB (M7: 8,284) and ms/tick is 2.03 (M7: 4.32). The colonists walked back and merged in 47 s. The end-of-mode summary measures the travel window plus the idle start shell (two 750² maps), not the loader window.
- 2026-12-11: Suite without `chunks` (`m8-final`): every mode passes with zero errors and within the hitch budget. A same-session M7 rebuild (`m7-today`) gives loader-window-open 8,679 MB / 2.85 ms/tick against M8's 7,502 / 2.03; recycle is 1.32 vs 1.31 ms/tick. Results in `docs/milestone-8-results.md`.
- 2026-12-11: PR #11 opened (base t3/milestone-7). Milestone 9 thread launched from t3/milestone-8.
