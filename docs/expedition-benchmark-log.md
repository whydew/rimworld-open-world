# Expedition benchmark

- 2026-12-12 — Checked QuickStart (30% world), PerfProbe and caravan coverage. Resolving wealth, worker count, camera cadence and comparison before implementation.
- Confirmed 20 workers plus six travelers, 7.5 s per view, all buildable structures and >=50k base wealth. Preparing a visible, isolated game run for repeatable PR comparisons.
- Visible layout probe placed 250 types after adding attachment walls. Route repeated at home 106421, market 184662, east 315874 and west 237638. First full run in maintenance/2026-12-12/expedition/travel.
- First travel attempt reached four windows but failed purchase with all 1000 silver remaining. Fixed TradeDeal.InSellablePosition for on-map caravan inventory and strengthened SelfTestCaravan. Added snapshot verification and a comparison script (synthetic +25% and failed-log rejection checked).
- Visible rerun in maintenance/2026-12-12/expedition/baseline, assembly SHA256 in build.sha256. Setup reached four windows, 26 pawns, 250 structures, 151589 total wealth at 1280x800.
- Trade spent 37 silver for ComponentIndustrial and snapshot hashes survived reload, but the outbound group assertion failed. Added per-pawn distance logs and a walk to gather remaining members after caravan leader arrival. Retesting in reference/.
- reference/ verified purchase and four destinations. Both caravans paused during return, so stopped this isolated run. Added the player-equivalent resume toggle for paused orders, logging the count.
- measured/ passed 513 checks, zero errors. Travel lasted 473.179 s at 161.30 TPS and 15.51 FPS with 102.47 ms p99, three splits, three merges, 74 recycles, zero resumes and 775 mined blocks. The 4.90 s worst frame coincided with an autosave interval.
- measured/expedition.csv has 193 rows. Replaying the same log produced zero deltas throughout, and a mismatched resolution was rejected. No separate PR revision was supplied.
- Trade passed 11/11. Caravan passed spendable silver on both runs, missed the ETA tolerance once (464 vs 150 ticks) and passed 54/54 on unchanged rerun. Removed staged game and caches, retaining run logs, test saves and report.
- Added the required before/after expedition comparison for every PR merge and performance task to AGENTS.md.
