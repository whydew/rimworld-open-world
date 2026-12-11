# Milestone 12: logo, banner and README — task log

Branch `t3/milestone-12`, stacked on `t3/milestone-11` (PR #14). Design: [open-world-design.md](open-world-design.md) item 12. Running unattended; open decisions go to [assumptions-to-review.md](assumptions-to-review.md).

## Progress

- 2026-12-11: Delegated images (Codex `gpt-6.1-sol`, medium: `About/Preview.png`, mod icon) and README (Opus `claude-opus-5-5`). `About/About.xml` renamed from "Milestone 0 spike" to "Open World" with a player description, version 0.1.0. Started the full suite (`maintenance/2026-12-11/m12-suite`, every mode including `chunks`, `baseline` last).
- 2026-12-11: README done (Opus, 134 lines, controls and settings checked against Source). Images done (Codex): `About/Preview.png` 1280×720 159 KB, `About/ModIcon.png` 256×256 33 KB; `Verse.ModMetaData.ModIconImagePath` loads `About/ModIcon.png`. `docs/final-summary.md` now covers Milestones 0–12.
- 2026-12-11: Full suite `m12-suite`: all 12 modes pass, zero errors, worst hitch 245 ms (`chunks`, 537/0). Baseline file restored. Checked in the game: banner and description on the Mods page, icon in Options → Mod options (`maintenance/2026-12-11/modlist/`). Results in `docs/milestone-12-results.md`.
- 2026-12-11: PR #15 opened (base `t3/milestone-11`). Kept `m12-suite` and `modlist` screenshots as evidence; image generator in `images/`.
