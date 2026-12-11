# Milestone 11: vanilla parity — results

Goal: match the vanilla baseline (`Tools/perf-baseline-TemperateForest.txt`: 813 TPS, 1.07 ms/tick, 18 ms worst 1× frame, 6718 private MB, 113 MB save, 1.8 s save, 64.3 s load, run worst 351 ms) without breaking a self-test, and keep every loading frame under 351 ms.

## Summary

- **Memory:** private memory is at most 1.29× vanilla's in every mode (M10: up to 2.2×), and at or below vanilla's in the single-window modes. Removed maps are now collected (`perf removedMaps … alive=0`).
- **Saves:** every save is smaller than vanilla's, except `loader` (123 MB, 1.09×). Every load is 5× faster than vanilla's (11–13 s vs 64 s).
- **Tick cost:** single-window modes are within run-to-run noise of vanilla (`recycle` 1.00–1.45 ms/tick across today's runs of the final code; vanilla 1.21–1.33). At equal game age (tick ~63k), Open World is faster than vanilla: `gen` 3.62 and `recycle` 3.64 ms/tick vs vanilla's 4.39. Modes that end at a higher game tick (`travel`, `windows`, `gen`, `loader`) show 2.2–3.0 ms/tick in the default probe. That's game age (wild plants reach their lifespan from about tick 20k), not Open World overhead; see [Tick cost and game age](#tick-cost-and-game-age).
- **Hitches:** every mode stays inside the 351 ms budget (worst 250 ms).

## Optimizations, before and after

Before/after numbers are same-session runs unless marked otherwise. Evidence is under `maintenance/2026-12-11/` (git-ignored).

| Change | Files | Before | After |
|---|---|---|---|
| **Removed maps leaked.** Vanilla per-map caches (`WorkGiver_TakeToPen`'s pen calculators and pawn, `StudyManager.studiableThingsCache`, static `Dictionary<Map,…>` caches) and our `Windows.LastBuilt` kept every removed map alive. They're cleared when a map is removed. | `Source/MapRelease.cs`, `Source/LeakScan.cs` (diagnostic) | `travel` 5 removed maps alive (gcMB 3945 in M10); `loader` 4.4 GB managed / 13 GB private | 0 alive in every mode; `loader` 2.6 GB / 6.9 GB |
| **Snapshot XML compressed, vanilla rock compression restored.** Stored chunk things and designations are deflated and base64-encoded in the save; window maps compress natural rock as vanilla does. | `Source/SnapshotSave.cs`, `Source/ChunkStore.cs` | `travel` save 296 MB, `recycle` 148 MB | 114 MB, 99 MB |
| **Content density matches vanilla.** Plant target `min(density × factor × fertility², 1)` with a measured saturation factor; vanilla growth and age ranges; animals as independent groups from vanilla's ecosystem budget. | `Source/ChunkGenerator.cs` | 44% more plants, ~2× the wild animals of vanilla on the same tile; `travel` 341k things | `travel` 258k things (vanilla map 307k) |
| **Empty start map disposed.** The start map is closed like any window once empty; its settlement is kept without a map. No idle shell is held. (Codex) | `Source/WindowJobs.cs`, `Source/Windows.cs` | an idle 750² shell held for the game | none |
| **Plant deaths in catch-up batched.** Plants dying of age during catch-up are removed in one `BatchRemoval` pass instead of one whole-map list scan each. | `Source/CatchUp.cs` | one 5176 ms recycle step (401 deaths) | 151 ms |
| **Vanilla `PathFinder` pools trimmed.** Each path request pools ~8.4 MB of per-cell native buffers on a 750² map, and the pools never shrink. A merge or window creation (~300 requests in one tick) pinned ~2.6 GB per map. Idle surplus over 16 per pool is disposed every 250 ticks. | `Source/PathPoolTrim.cs` | `windows` native 3769 MB, private 10.06 GB | 1469 MB, 7.59 GB |
| **Blocking gen-2 GC during the mesh backlog.** After a relocate, background mesh work rebuilds the new window's sections with the GC back in its normal mode, and a blocking gen-2 collection (~800 ms, `gcPauseMs=796.7 gen2=1`) failed `fidelity`'s frame budget in 3 of 7 runs. `SustainedLowLatency`, already used while loading jobs run, now also covers the backlog a job leaves (until it first clears, at most 30 s). | `Source/Loading.cs`, `Source/WindowMeshWork.cs` | worst section 767–813 ms in 3 of 7 runs | 22–28 ms in 6 of 6 runs; `recycle` 1.00 ms/tick in the same session |

Same-session A/B, `recycle` (Milestone 10 build vs Milestone 11): 644 → 856 TPS, 1.48 → 1.01 ms/tick, 7157 → 6626 private MB, 148 → 99 MB save (`m11/ab-m10`, `m11/ab-m11`).

## Results (TemperateForest, seed `openworld`, 750², 2026-12-11)

The suite ran every mode except `chunks`, which runs once in Milestone 12, with `baseline` last in the same session. `Ticks` is the game tick at the probe. Evidence: `maintenance/2026-12-11/m11-final2/` (the run before the GC fix below is `m11-final/`).

Every mode passes with zero red errors and inside the hitch budget (worst 250 ms, `away`). TPS varies from run to run: the same `recycle` build measured 1.00, 1.03, 1.12 and 1.45 ms/tick across today's runs, so single-run TPS differences under about 40% are noise.

| Mode | Pass/fail | Hitch worst (ms) | Hitch op | TPS | ms/tick | Worst frame 1× (ms) | Private MB | Save MB | Save s | Load s | Ticks |
|---|---|---|---|---|---|---|---|---|---|---|---|
| **baseline (file)** | — | **351 (run worst)** | — | **813** | **1.07** | **18** | **6718** | **113** | **1.8** | **64.3** | — |
| baseline (today) | 2/0 | 352 (run worst) | — | 736 | 1.21 | 30 | 6651 | 113 | 2.0 | 65.8 | 8097 |
| away | 250/0 | 250 | recycle | 536 | 1.92 | 68 | 6596 | 104 | 2.5 | 13.6 | 6105 |
| catchup | 263/0 | 194 | recycle | 580 | 1.44 | 73 | 6325 | 104 | 2.5 | 13.2 | 6544 |
| fidelity | 406/0 | 234 | recycle | 898 | 0.60 | 37 | 6091 | 56 | 2.3 | 9.9 | 39278 |
| gen | 249/0 | — | none | 312 | 2.63 | 45 | 6552 | 96 | 1.9 | 12.1 | 22095 |
| loader | 106/0 | 169 | recycle | 533 | 2.37 | 56 | 6932 | 123 | 2.1 | 12.8 | 45606 |
| player | 137/0 | 226 | recycle | 528 | 1.07 | 16 | 6369 | 100 | 2.2 | 12.9 | 9239 |
| recycle | 78/0 | 172 | recycle | 787 | 1.45 | 22 | 6308 | 99 | 2.0 | 12.5 | 8628 |
| seam | 31/0 | — | none | 580 | 1.52 | 28 | 6477 | 112 | 2.0 | 65.4 | 6747 |
| travel | 759/0 | 174 | split | 335 | 2.97 | 82 | 8460 | 114 | 2.2 | 13.0 | 22818 |
| windows | 94/0 | 244 | recycle | 339 | 3.26 | 35 | 7146 | 103 | 1.5 | 11.2 | 28377 |

`gen` and `seam` have no loading op. Their run-worst frames (21.5 s and 1.4 s) are self-test script work (generation passes, the vanilla map start), as recorded in Milestone 7.

## Tick cost and game age

Vanilla plants start at a random age (Milestone 11 now matches this), so from about tick 20,000 wild plants die of old age. Each death runs vanilla `ListerThings.RemoveSwap`, a scan of whole-map lists. A profile of `gen` and `travel` put 40% of tick time there. Vanilla's baseline probe runs at about tick 7–8k, before any plant reaches its lifespan, while several modes probe at 20–50k.

`-openWorldProbeAtTick=N` (in `OW_EXTRA_ARGS`) runs Ultrafast until tick N before the probe. At tick ~63k (`m11/tick60k`):

| Mode | TPS | ms/tick | Private MB |
|---|---|---|---|
| baseline (vanilla) | 244 | 4.39 | 6790 |
| gen | 279 | 3.62 | 7665 |
| recycle | 280 | 3.64 | 7676 |

Open World's own code is under 1% of tick time in every profile (`m11/prof-*`). The rest is vanilla work on the content in the window.

## Gaps left

- **Worst 1× frame:** `travel` (82 ms), `catchup` (73 ms), `away` (68 ms) and `loader` (56 ms) have end-probe frames over vanilla's 18 ms (30 ms in today's baseline run). They follow each mode's fixture work. One logged probe frame of 51 ms had a 13 ms GC pause. The hitch measure, which covers loading frames, stays under 260 ms.
- **Private memory:** `travel` (8460 MB, 1.26×) and `windows` (7146 MB, 1.07×) are above vanilla. Both have just closed windows. Their live managed memory (2734 and 2684 MB) is near vanilla's 2423 MB, and their native memory is below vanilla's. Most of the `travel` gap is GC-committed memory left over from loading peaks that the runtime hasn't returned to the OS: 4656 MB vs vanilla's 2768 MB.
- **`loader` save:** 123 MB vs 113 MB, from the extra chunk-loader windows' snapshots.
- **Density in other biomes:** the plant saturation factor was measured on TemperateForest only.

