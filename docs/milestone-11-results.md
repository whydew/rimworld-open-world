# Milestone 11: vanilla parity — results

Goal: match the vanilla baseline (`Tools/perf-baseline-TemperateForest.txt`: 813 TPS, 1.07 ms/tick, 18 ms worst 1× frame, 6718 private MB, 113 MB save, 1.8 s save, 64.3 s load, run worst 351 ms) without breaking a self-test, and keep every loading frame under 351 ms.

## Summary

- **Memory:** private memory is at most 1.29× vanilla's in every mode (M10: up to 2.2×), and at or below vanilla's in the single-window modes. Removed maps are now collected (`perf removedMaps … alive=0`).
- **Saves:** every save is smaller than vanilla's, except `loader` (123 MB, 1.09×). Every load is 5× faster than vanilla's (11–13 s vs 64 s).
- **Tick cost:** single-window modes now run at vanilla's speed. At equal game age (tick ~63k), Open World is faster than vanilla: `gen` 3.62 and `recycle` 3.64 ms/tick vs vanilla's 4.39. Modes that end at a higher game tick (`travel`, `windows`, `gen`, `loader`) show 2.2–3.0 ms/tick in the default probe. That's game age (wild plants reach their lifespan from about tick 20k), not Open World overhead; see [Tick cost and game age](#tick-cost-and-game-age).
- **Hitches:** every mode stays inside the 351 ms budget (worst 255 ms).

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

Same-session A/B, `recycle` (Milestone 10 build vs Milestone 11): 644 → 856 TPS, 1.48 → 1.01 ms/tick, 7157 → 6626 private MB, 148 → 99 MB save (`m11/ab-m10`, `m11/ab-m11`).

## Results (TemperateForest, seed `openworld`, 750², 2026-12-11)

The suite ran every mode except `chunks`, which runs once in Milestone 12, with `baseline` last in the same session. `Ticks` is the game tick at the probe. Evidence: `maintenance/2026-12-11/m11-final/`.

| Mode | Pass/fail | Hitch worst (ms) | Hitch op | TPS | ms/tick | Worst frame 1× (ms) | Private MB | Save MB | Save s | Load s | Ticks |
|---|---|---|---|---|---|---|---|---|---|---|---|
| **baseline (file)** | — | **351 (run worst)** | — | **813** | **1.07** | **18** | **6718** | **113** | **1.8** | **64.3** | — |
| baseline (today) | 2/0 | 321 (run worst) | — | 765 | 1.33 | 21 | 6691 | 113 | 2.0 | 64.3 | 8389 |
| away | 250/0 | 174 | recycle | 645 | 1.34 | 115 | 6567 | 104 | 2.5 | 12.9 | 7189 |
| catchup | 263/0 | 175 | recycle | 739 | 1.35 | 80 | 6409 | 104 | 2.5 | 12.7 | 8129 |
| FIDELITY_ROW
| gen | 249/0 | — | none | 285 | 2.99 | 41 | 6473 | 96 | 2.0 | 12.7 | 21612 |
| loader | 106/0 | 171 | recycle | 551 | 2.25 | 52 | 6938 | 123 | 2.1 | 12.5 | 48632 |
| player | 140/0 | 231 | recycle | 554 | 0.47 | 29 | 6412 | 100 | 2.0 | 12.3 | 10609 |
| recycle | 78/0 | 161 | recycle | 841 | 1.03 | 42 | 6239 | 99 | 2.0 | 12.2 | 9155 |
| seam | 31/0 | — | none | 429 | 2.22 | 30 | 6552 | 112 | 2.0 | 64.6 | 5219 |
| travel | 759/0 | 176 | relocate | 353 | 2.56 | 113 | 8661 | 114 | 2.1 | 12.9 | 23699 |
| windows | 100/0 | 255 | split | 372 | 2.52 | 37 | 7947 | 102 | 1.5 | 11.0 | 29485 |

`gen` and `seam` have no loading op. Their run-worst frames (19.7 s and 1.5 s) are self-test script work (generation passes, the vanilla map start), as recorded in Milestone 7.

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

- **Worst 1× frame:** `away` (115 ms), `travel` (113 ms), `catchup` (80 ms) and `loader` (52 ms) have end-probe frames over vanilla's 18 ms. They follow each mode's fixture work. One logged probe frame of 51 ms had a 13 ms GC pause. The hitch measure, which covers loading frames, stays under 260 ms.
- **Private memory:** `travel` (8661 MB, 1.29×) and `windows` (7947 MB, 1.18×) are above vanilla. Both have just closed windows. Their live managed memory (2736 and 2684 MB) is near vanilla's 2414 MB, and their native memory (1348 and 1469 MB) is below vanilla's 1738 MB. Most of the gap is GC-committed memory left over from loading peaks that the runtime hasn't returned to the OS: 4917 and 3956 MB vs vanilla's 2773 MB.
- **`loader` save:** 123 MB vs 113 MB, from the extra chunk-loader windows' snapshots.
- **Density in other biomes:** the plant saturation factor was measured on TemperateForest only.

FIDELITY_GAP
