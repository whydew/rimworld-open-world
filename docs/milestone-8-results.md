# Milestone 8: small loader windows — results

## What changed

A window whose anchors are all chunk loaders is now a **fixed window**: a small, plain map, not a 750² torus.

| | Before (Milestone 7) | Now |
|---|---|---|
| Loader window size | 750×750 torus (15×15 chunks) | S×S chunks, S = 3 for one loader (150×150 cells); a cluster gets its bounding box plus 1 chunk, up to 15 |
| Addressing | `local = global mod 750`, shared by every window | Per window. Torus windows are unchanged. Fixed windows count from their origin. |
| Wrap edge, recycles | Yes | None. A fixed window never moves, and its map edges are real edges. |
| Merge | Newer into older | A fixed window is always absorbed. It merges when a colonist's window comes within 3 chunks of its loader. |
| Loaders left by fast travel | Kept the whole old 750² window | Moved into a fixed window ("shrink"). The old window closes, or the start map idles. |

Supporting changes:
- `GlobalGrid.SlotOf`, `SlotRect`, `Slots` and `WindowSize` are gone. Every caller now uses its window's geometry (`Window.SlotRect`, `SlotIndex`, `LocalCell`, `Center`, `Slots`, `Fixed`).
- Snapshots handed between windows are rebased to the receiving window's slot. Pawns are translated through global cells.
- A handover's restore now runs in bounded steps, like a fill.
- `Cylinder` is untouched: every torus map is still 750². Fixed maps are never enabled as toruses. Checks that mean "is an open-world window" (slot entry, void regions, mesh budget, caravans, the water-body guard) now also cover fixed maps.

The `loader` self-test checks:
- the 3×3, 150×150 non-torus window, with no wrap walls and no recycles;
- that the window survives save/load;
- a merge triggered by colonists **walking** back (47 s), after which the fixed map is removed;
- shrink after fast travel;
- disposal when the loader is destroyed.

## Results (TemperateForest, seed `openworld`, 750², 2026-12-11, HEAD `deff42f`)

Every mode except `chunks` was run. `chunks` runs once in Milestone 12 (decision of 2026-12-11). Every mode passes with zero red errors and stays inside the hitch budget (vanilla's 351 ms).

| Mode | Pass/fail | Hitch worst (ms) | Hitch op | TPS | ms/tick | Worst frame 1× (ms) | Private MB | Save MB | Save s | Load s |
|---|---|---|---|---|---|---|---|---|---|---|
| **baseline (vanilla)** | — | **351 (run worst)** | — | **813** | **1.07** | **18** | **6718** | **113** | **1.8** | **64.3** |
| M7 today (loader) | 122/0 | 197 | split | 708 | 1.08 | 24 | 14713 | 307 | 2.9 | 24.0 |
| M7 today (recycle) | 78/0 | 180 | recycle | 697 | 1.32 | 34 | 7214 | 148 | 2.3 | 14.8 |
| loader | 105/0 | 196 | recycle | 697 | 0.92 | 17 | 14644 | 304 | 3.1 | 23.7 |
| away | 247/0 | 198 | recycle | 593 | 1.58 | 47 | 7361 | 194 | 2.9 | 17.1 |
| travel | 735/0 | 222 | relocate | 544 | 1.69 | 21 | 10395 | 301 | 3.0 | 20.9 |
| windows | 100/0 | 200 | recycle | 544 | 1.70 | 35 | 11555 | 197 | 2.0 | 16.5 |
| recycle | 78/0 | 180 | recycle | 667 | 1.31 | 34 | 7117 | 148 | 2.4 | 14.5 |
| catchup | 254/0 | 190 | recycle | 658 | 1.34 | 21 | 7220 | 195 | 2.9 | 17.0 |
| seam | 31/0 | — | none | 619 | 1.42 | 30 | 6590 | 113 | 2.1 | 64.0 |
| gen | 249/0 | — | none | 691 | 1.32 | 33 | 7192 | 127 | 2.0 | 14.3 |
| player | 137/0 | 325 | recycle | 414 | 1.25 | 21 | 7217 | 152 | 2.6 | 14.9 |

The "M7 today" rows are the Milestone 7 build (785e214), rebuilt and run in the same session. TPS on this machine drifts between sessions (see the Milestone 7 results).

### Loader window memory and tick cost

The mode's end-of-run summary is taken after the loader is gone. Both builds then hold the same two 750² maps: the travelling window and the idle start shell. So the summary rows above can't show the change. The mid-test `perf loader` lines measure 20 s with the loader window open:

| Same session | 1 window: private MB | 1 window: ms/tick | Loader window open: private MB | Loader window open: ms/tick | Memory added by the loader window |
|---|---|---|---|---|---|
| Milestone 7 | 7227 | 1.61 | 8679 | 2.85 | +1452 MB |
| Milestone 8 | 7231 | 2.05 | 7502 | 2.03 | **+271 MB** |

With the loader window open, ms/tick is 2.03 against Milestone 7's 2.85. The 20 s probe is noisy: the one-window lines differ by 0.44 ms between the two builds, while the steadier end-of-run probes agree (recycle 1.31 vs 1.32). Loading steps are no slower than Milestone 7's: the worst `player` step is 190 ms (M7 197). Its 325 ms hitch frame is that step plus ordinary frame work.

## Known gaps

- **The idle start shell** stays a full 750² map once the group has left it (Milestone 7 decision). It dominates the loader mode's end-state memory. This is Milestone 11 (vanilla parity) work.
- **Real edges.** A fixed window's map edges are real, so vanilla edge behaviour (animals leaving, edge arrivals) applies there.
- **Player animals.** A player animal left beside a loader keeps the old window from shrinking (it counts as a traveller).
- **Wide clusters.** Loader clusters wider than 13 chunks are clamped to a 15×15 fixed window. Farther loaders stay in the old window.
