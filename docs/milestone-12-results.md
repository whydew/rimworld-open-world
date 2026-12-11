# Milestone 12: logo, banner and README — results

## What changed

| File | What |
|---|---|
| `About/Preview.png` | 1280×720, 159 KB banner (Codex `gpt-6.1-sol`): the title over a chunk grid and a road to the horizon. Shown in the mod list's detail pane and used as the Workshop preview (under Steam's 1 MB limit). |
| `About/ModIcon.png` | 256×256, 33 KB emblem in the same style. RimWorld 1.7 loads it from `Verse.ModMetaData.ModIconImagePath` (`About/ModIcon.png`). It shows next to the mod's name in **Options → Mod options**; the Mods list's left icon shows the mod's source (Steam, local or official), not this file. |
| `About/About.xml` | Name "Open World" (was "Open World (Milestone 0 spike)"), a player-facing description, version 0.1.0. |
| `README.md` | Rewritten by Opus `claude-opus-5-5` as the Workshop page: what it does, how to play, settings, requirements, compatibility and known limits, and a short developer section. Controls, building costs and setting defaults were checked against `Source/` and `Defs/`. |
| `docs/final-summary.md` | Now covers Milestones 0–12 with every stacked PR. |

Checked in the game (`maintenance/2026-12-11/modlist/`): the Mods page shows the banner, name, version 0.1.0 and description for Open World; Options → Mod options shows the icon. No errors in `Player.log`.

No code changed in this milestone.

## Full suite (TemperateForest, seed `openworld`, 750², 2026-12-11)

Every mode, including `chunks` (its first run since Milestone 10), with `baseline` last. Evidence: `maintenance/2026-12-11/m12-suite/` (git-ignored). Every mode passes with zero red errors and inside the hitch budget (worst 245 ms, `chunks`, vs vanilla's 351 ms). The baseline file was restored after the run.

| Mode | Pass/fail | Hitch worst (ms) | Hitch op | TPS | ms/tick | Worst frame 1× (ms) | Private MB | Save MB | Save s | Load s | Ticks |
|---|---|---|---|---|---|---|---|---|---|---|---|
| **baseline (file)** | — | **351 (run worst)** | — | **813** | **1.07** | **18** | **6718** | **113** | **1.8** | **64.3** | — |
| baseline (today) | 2/0 | 342 (run worst) | — | 728 | 1.30 | 23 | 6718 | 113 | 2.1 | 65.5 | 7991 |
| away | 250/0 | 202 | recycle | 729 | 1.20 | 23 | 6400 | 104 | 2.4 | 12.8 | 8034 |
| catchup | 263/0 | 178 | recycle | 598 | 1.54 | 25 | 6413 | 104 | 2.5 | 13.1 | 6710 |
| chunks | 537/0 | 245 | recycle | 287 | 3.17 | 29 | 7009 | 119 | 1.9 | 13.0 | 93832 |
| fidelity | 406/0 | 176 | relocate | 898 | 0.44 | 44 | 6129 | 56 | 2.2 | 9.9 | 39770 |
| gen | 249/0 | — | none | 316 | 2.79 | 35 | 6506 | 96 | 2.0 | 12.4 | 22433 |
| loader | 106/0 | 212 | recycle | 521 | 2.11 | 15 | 6894 | 123 | 2.0 | 12.7 | 46096 |
| player | 140/0 | 217 | recycle | 571 | 0.96 | 178 | 6370 | 100 | 2.5 | 12.3 | 9566 |
| recycle | 78/0 | 180 | recycle | 809 | 1.17 | 23 | 6240 | 99 | 2.0 | 12.5 | 8843 |
| seam | 31/0 | — | none | 527 | 1.85 | 36 | 6446 | 112 | 1.9 | 65.4 | 6214 |
| travel | 759/0 | 171 | split | 344 | 2.76 | 60 | 8726 | 114 | 2.2 | 13.0 | 22846 |
| windows | 100/0 | 219 | split | 305 | 3.31 | 54 | 7872 | 103 | 1.6 | 11.3 | 28515 |

`gen` and `seam` have no loading op; their run-worst frames (22.2 s and 1.4 s) are self-test script work, as in Milestone 11.

Notes:
- `chunks` probes at tick ~94k, the oldest game of any mode, so its 3.17 ms/tick follows Milestone 11's game-age finding (vanilla was 4.39 ms/tick at tick ~63k).
- `player`'s worst 1× frame is 178 ms (16 ms in Milestone 11) with identical code; it's one frame in the end probe, outside loading work. `windows` private memory is 7872 MB (7146 in Milestone 11). Both are single runs and inside the run-to-run variation Milestone 11 recorded; they were not rerun.
