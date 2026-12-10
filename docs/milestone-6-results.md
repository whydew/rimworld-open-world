# Milestone 6: vanilla baseline test — results

The `baseline` self-test runs vanilla RimWorld with no Harmony and no Open World. Every self-test now ends with the same perf probe, so each one reports its numbers next to the baseline. This milestone only measures; Milestone 11 closes the gap. Log: [milestone-6-log.md](milestone-6-log.md).

## How it works

- **No-mods driver.** `Baseline/` is a measurement-only mod (`matt.openworld.baseline`). It has no Harmony, no patches and no defs. Vanilla `-quicktest` always makes a 250² map with a random seed, so the baseline starts the game itself, the way the vanilla new-colony pages do. Its per-frame hook is a `GameComponent`. Log or dev-mode timing can't give TPS, frame times or save/load numbers, so this is the most faithful way to drive it.
- **Same world.** `Source/Perf/QuickStart.cs` starts both kinds of run the same way: Crashlanded, Cassandra Rough, 30% coverage, seed `openworld`, the first settleable TemperateForest tile, 750², and the same official DLCs. Self-tests used a random seed before.
- **Same probe.** `Source/Perf/PerfProbe.cs` is compiled into both assemblies. At the end of every mode it puts the camera on the map centre at zoom 30 and waits 2 s. It then measures 10 s at 1× (fps, worst frame) and 10 s at Ultrafast (TPS, ms/tick), memory after a GC, and a save followed by a reload. It logs one line: `[OWTEST] perf summary mode=…`.
- **Comparison.** `Tools/selftest.ps1 -Mode baseline` writes the summary line to `Tools/perf-baseline-TemperateForest.txt`, but only from a clean, fresh run. Every other mode prints `[OWTEST] perf vs baseline <metric>: <value> vs <baseline> (x<ratio>)` and writes those lines to `<OutDir>\perf-vs-baseline.txt`. The script refuses to compare when the biome, seed or size differ.

## Results (TemperateForest, seed `openworld`, 750², 2026-12-10)

All modes pass with zero red errors (`maintenance/2026-12-10/m6-final2`, baseline `m6-try2`).

| Mode | Pass/fail | TPS | ms/tick | Worst frame 1× (ms) | Run worst frame (ms) | Private MB | Save MB | Save s | Load s |
|---|---|---|---|---|---|---|---|---|---|
| **baseline (vanilla)** | 2/0 | **813** | **1.07** | **18** | **351** | **6718** | **113** | **1.8** | **64.3** |
| away | 37/0 | 624 | 1.53 | 78 | 9878 | 6992 | 194 | 2.9 | 16.6 |
| loader | 48/0 | 570 | 1.63 | 49 | 13893 | 13848 | 290 | 2.7 | 18.3 |
| windows | 29/0 | 632 | 1.43 | 15 | 9512 | 13874 | 205 | 2.1 | 14.8 |
| recycle | 10/0 | 751 | 1.36 | 15 | 788 | 6739 | 148 | 2.6 | 14.0 |
| catchup | 44/0 | 542 | 1.57 | 353 | 9170 | 7097 | 195 | 3.0 | 17.4 |
| gen | 249/0 | 561 | 1.63 | 14 | 42163 | 6856 | 128 | 2.2 | 13.5 |
| player | 128/0 | 613 | 1.52 | 23 | 3355 | 6876 | 151 | 2.6 | 14.6 |
| seam | 31/0 | 536 | 1.66 | 33 | 1582 | 6674 | 113 | 2.2 | 62.4 |
| travel | 44/0 | 672 | 1.46 | 16 | 9467 | 8804 | 296 | 2.9 | 19.0 |
| chunks | 276/0 | 811 | 1.14 | 16 | 104107 | 9661 | 291 | 2.6 | 19.7 |

What the gap shows:

- **Tick cost.** Ticks cost 1.1–1.7 ms against vanilla's 1.07 ms, so TPS runs 0–34% lower. It varies by about ±15% from run to run, so compare one mode with itself over time. Don't read much into a single row.
- **Hitches.** The worst frame over a run is 0.8–104 s against vanilla's 0.35 s. It includes frames where the test script itself does heavy work (forced fast travel, splits, fixture building, a scripted save), so it is an upper bound. It is still the number Milestone 7 has to bring down. `catchup` and `away` also have 1× worst frames of 78–353 ms, against vanilla's 18 ms.
- **Memory.** Memory is level with vanilla for one window. A second window (`loader`, `windows`) doubles private memory to about 13.9 GB, and it isn't returned after the merge.
- **Save size.** Saves are 113–296 MB against vanilla's 113 MB, because stored chunks add to them.
- **Load time.** Open World loads faster than vanilla: 13–20 s against 64 s. That comes from the map content: `seam` uses vanilla's map generator and loads in 62 s. Vanilla's own load takes 60 s before `LoadedGame`. Milestone 11 should find out what vanilla does with that map that the Open World generator's map avoids.

## Fixes found by the new probe

- **Stale torus map.** `Cylinder` kept the previous game's map after a reload, and `CameraDriver.Update` read its size at shutdown (red NREs in `seam`). It now forgets every map in a postfix on `MemoryUtility.ClearAllMapsAndWorld` (`Source/Cylinder.cs`).
- **Travel door check.** `travel` compared a 1×1 door's rotation, which vanilla recomputes from the adjacent walls every time the door is drawn (`Building_Door.DoorPreDraw`). The fixed seed made it show up. The test no longer compares it (`Source/SelfTestTravel.cs`).
- **Codex review.** The review's three findings are fixed: the comparison metadata must match, the probe camera is fixed, and only a clean run can replace the baseline.

## Known gaps

- The baseline is one machine, one biome and one seed. Re-run `-Mode baseline` after a game update or on another machine.
- `chunks` takes about 45 minutes, because of its real-time walk through dense forest.
- The probe saves `OpenWorld_perf_<mode>` into the player-data Saves folder, as the existing self-tests already do with their own saves.
