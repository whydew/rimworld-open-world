# Milestone 7: seamless loading — results

## What changed

Loading work no longer runs in one frame. Splits, merges, handovers, closes, fast travel, recycles and settlement generation are all **jobs**: main-thread step sequences run by `Source/Loading.cs`.
- The runner does about 6 ms of steps per frame, with at least one step per frame.
- Jobs run one at a time, in order.
- `Loading.Flush()` drains the queue before a save.

| Area | Before | Now |
|---|---|---|
| New window maps | `GenerateMap` in one frame | Built in guarded steps on a hidden, suspended map (`WindowCreation.cs`). The start map is kept as an idle shell for reuse. |
| Split, fast travel, merge | Built and swapped in one frame | Build-then-swap: the destination is fully built, and its arrival area is warmed before the group moves. |
| Recycles | One frame | Each edge slot moves in its own step (`Window.RecycleSteps`). Dense chunk restores and fresh fills are split into batches (`perf fill` lines). |
| Settlements | BaseGen in one frame | BaseGen runs one symbol per step. |
| Meshes | Rebuilt on demand | Visible-section rebuilds are capped at about 6 ms per frame across all maps. Arrival areas are warmed before the swap. |

Vanilla costs that only showed up at this scale:

| Cost | Where it was | Fix |
|---|---|---|
| Ground-scatter points: ~3 s per new map | Blue noise over every cell | All windows share one point set (`WindowMeshes.cs`). |
| Incremental path-data update: ~7 µs per changed cell (1.4 s after a split) | Every pathfinder tick after a large change | Batches over 12,000 cells use the full recompute, about 80 ms (`PathDataBatch.cs`). |
| Blocking gen-2 GC: 1.5–2.2 s on a heap of about 4 GB | Mid-job | `SustainedLowLatency` while jobs run. A collection under the load screen after a save loads. |

## How the budget is measured

**Hitch worst frame** is the worst frame in which loading work ran.
- A frame is attributed to the job operations marked in it (`PerfProbe.Hitch`).
- Frames that held self-test script work are excluded:
  - the frame after a script step;
  - a job-completion frame that runs self-test hooks and checks.
- The first 5 playable frames after a save load run no loading work.
- `selftest.ps1` compares the hitch worst frame with the vanilla baseline's `runWorstFrameMs` of 351.38 ms. It prints `perf hitch budget … PASS/FAIL`.

`runWorstFrameMs` still includes self-test script work, so it isn't a loading measure. Examples are chunk-store sweeps and generation passes timed by the test, which reach 35–140 s in gen and chunks.

## Results (TemperateForest, seed `openworld`, 750², 2026-12-11, HEAD `ff23dc4`)

TPS on this machine dropped during the session. The Milestone 6 build measured 491 tps / 1.96 ms per tick in `recycle` at 00:20, against 751 / 1.36 earlier the same day. Read TPS against "M6 today", not against the Milestone 6 table.

| Mode | Pass/fail | Hitch worst (ms) | Hitch op | TPS | ms/tick | Worst frame 1× (ms) | Private MB | Save MB | Save s | Load s |
|---|---|---|---|---|---|---|---|---|---|---|
| **baseline (vanilla)** | — | **351 (run worst)** | — | **813** | **1.07** | **18** | **6718** | **113** | **1.8** | **64.3** |
| M6 today (recycle) | 10/0 | — | — | 491 | 1.96 | — | — | — | — | — |
| away | 247/0 | 207 | recycle | 332 | 2.85 | 22 | 7387 | 194 | 3.1 | 19.1 |
| loader | 122/0 | 215 | recycle | 433 | 2.27 | 20 | 15198 | 303 | 3.2 | 25.7 |
| travel | 735/0 | 315 | relocate | 309 | 2.80 | 18 | 10265 | 301 | 3.2 | 21.8 |
| windows | 100/0 | 194 | split | 543 | 1.73 | 24 | 12000 | 195 | 2.0 | 16.6 |
| recycle | 78/0 | 203 | recycle | 474 | 1.90 | 22 | 7043 | 148 | 2.5 | 15.5 |
| catchup | 254/0 | 227 | recycle | 486 | 1.70 | 26 | 7281 | 195 | 3.1 | 18.0 |
| chunks | 639/0 | 272 | recycle | 678 | 1.42 | 32 | 8065 | 294 | 2.7 | 21.6 |
| seam | 31/0 | — | none | 636 | 1.34 | 32 | 6610 | 112 | 2.3 | 64.0 |
| gen | 249/0 | — | none | 671 | 1.33 | 18 | 7139 | 127 | 2.0 | 14.0 |
| player | 137/0 | 274 | recycle | 417 | 1.40 | 24 | 7200 | 152 | 2.4 | 15.0 |

The windows row comes from a rerun after a test-timing fix (`m7-final3w`); the other rows come from `m7-final3`. Every mode has zero red errors, and every mode is within the hitch budget. For comparison, Milestone 6's run-worst frames reached 9.5–13.9 s for splits, fast travel and merges, and 104 s in chunks.

## Known gaps

- **TPS and memory.** These are still well behind vanilla, at about 1.3–2.8 ms per tick against 1.07, and the loader and windows modes use up to about 2.3× vanilla's private memory. Milestone 7 didn't target them. Against the Milestone 6 build on the same machine, recycle is now 1.90–2.07 ms per tick against 1.96.
- **Stale meshes.** A section that changed recently can show its old mesh for a few frames, because of the 6 ms mesh budget.
- **Post-load frames.** The first frame after a save load is still slow on its own (about 1.7 s). Loading jobs are deferred past it, and it isn't counted as a hitch.
- **No prediction.** Windows for likely splits or fast-travel destinations are not pre-built. Build-then-swap keeps every frame inside the budget without it, so prediction was left out (YAGNI). See `docs/assumptions-to-review.md`.
