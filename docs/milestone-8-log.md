# Milestone 8: small loader windows — task log

Branch `t3/milestone-8`, stacked on `t3/milestone-7` (PR #10). Design: [open-world-design.md](open-world-design.md) item 8. Running unattended; open decisions go to [assumptions-to-review.md](assumptions-to-review.md).

## Progress

- 2026-12-11: Design: a loader-only window is a *fixed* window, a plain (non-torus) S×S-chunk map (S = 3 for one loader) addressed from its origin, which never recycles and has no wrap edge. All torus windows stay 750². Snapshots moving between windows rebase through global cells. Brief to Codex: `maintenance/2026-12-11/m8/brief-A.md`.
- 2026-12-11: Codex implemented the design (deff42f; `maintenance/2026-12-11/m8/result-A.md`). Build has zero warnings.
- 2026-12-11: `loader` in game (`m8-a1`): 105/0, hitch 196 ms PASS. With the loader window split off, private memory is 7,502 MB (M7: 8,284) and ms/tick is 2.03 (M7: 4.32). The colonists walked back and merged in 47 s. The end-of-mode summary measures the travel window plus the idle start shell (two 750² maps), not the loader window.
