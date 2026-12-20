# Pre-1.0 performance pass

- Started three serial visible Release expeditions at 32cbdbbbaaad2d688f0b8a3f9400e80094fea0a6. Evidence under maintenance/2026-12-19/loaded/base{1,2,3}/expedition.csv. Tracked cs, ps1 and py files counted with ReadAllLines (117 files, 27967 lines).
- Reviewed history (history.txt), merged PRs and nine closed issues. Existing CsCheck suite covers 19 regression properties plus invariant checks.
- Excluded base1 (476 pass, 1 timing failure, zero errors). Chunk (6162,1347) spent 435.6 ms generating, separate 2266.75 ms Gen2 pause. Main-thread trace of 25 s after the failure saw 2404 ms in UnloadManySteps including 1280 ms in TickList.RemoveWhere. Loading updates allocated 6770 MB across the run.
- All five launches verified DLL 35714DEF… (remote main matches). Clean base2/base3/base5 medians 353.28 TPS, 17.35 FPS, 112.46 ms p99, 10.41 s load. Stopped base4 after 618 no-reachable-cell warnings for Hya on return. Game handed back for merge tests.
- Both new properties failed under mutations (map-scoped rain forgotten, replacement image dropped) then 45/45 passed with stock code. See mutant.txt and safety.txt.
- Candidate A uses owner.Keys in UnloadManySteps, delegates TryGetFrozen to TryGetFrozenTile and replaces duplicate haul compaction with List.RemoveAll. Local Release 45/45 and report checks pass.
- Local 11-slot probe (owner.txt, 26 alternating samples of 15 passes) 1.1752 to 0.7343 ms and 2770776 to 1090736 bytes per build and traversal. No claim on end-to-end speed. Rejected tick-list shortcuts with ID collision risk or little synthetic benefit.
- Candidate A DLL 9BB76375… passed cand2/4/5, failed cand1/3 at chunk (6159,1356) during generation (488 and 434 ms). Stock control base6 used the same verified DLL and passed. All runs warn on external memory. Candidate medians 341.25 TPS / 17.15 FPS / 112.99 ms p99 / 10.44 s load, lower allocations but worse throughput.
- A passed eight of nine modes. Stream crossed all six but strip 2 never sampled clean. B (75B2E8A8…) failed snapshot equality in b1, save retained. Rejected both variants. Trial C preserves original collection types, separate passes and ordering and only reserves space before insertion.

## Scope and evidence

Each directory below is relative to maintenance/2026-12-19/loaded. Each passing expedition has expedition.csv and a DLL hash. Compared the same visible 550-square, 100% coverage, openworld seed, all DLC route. All series flagged external memory pressure. The harness still checks the timing thresholds and game errors. Differences of a few percent are inconclusive.

| Build | Passing expeditions | Exclusions |
| --- | --- | --- |
| 32cbdbb, 35714DEF | base2, base3, base5, base6 | base1 generation, base4 walker stuck |
| A, 9BB76375 | cand2, cand4, cand5 | cand1 and cand3 generation |
| B, 75B2E8A8 | b2, b3, b4 | b1 stored snapshot hash mismatch after reload, no differing chunk identified |
| C, F52F067A | c1, c3 | c2 generation |

- cand1, cand3 and c2 all hit a 433–524 ms generation step at (6159,1356) with no GC pause during that step. Separate 2363 ms Gen2 pause in cand2. Failed runs are diagnostic only.
- A removed the second cell index and delegated the identical frozen-tile lookup and haul-list filtering. B also fused thing discovery and capture. A regressed median throughput and failed one streaming check, B failed a round-trip once. Neither is retained. No unverified API, compatibility hook or feature deletions.
- Existing regression properties cover 19 cases. Reviewed the 40 history search hits (including duplicates, docs and harness changes) and nine closed issues. Added a generated rain-controller ownership check related to #84 and a frozen image index check. The latter does not cover the #55 GPU crash. Full historical conversion and mutation testing remain incomplete. #73, #78, #82–84, #94, #96 and #97 involve game-owned power, fog, ownership or serialization state requiring live fixtures. Ownership alone does not verify flood recession.

| Invariant | Label | Evidence |
| --- | --- | --- |
| Flood controller remains map-scoped at any sampled cell | Tested (not proved) | Bug_f8994c9 failed with classification disabled |
| Frozen bytes and format follow the last nonempty write across wrap aliases | Tested (not proved) | FrozenLookups failed with replacement bytes dropped |
| Every walker reaches home on the benchmark route | Counterexample | base4, Hya at (307349,0,67478), 618 warnings |
| Every stored snapshot comparison succeeds | Counterexample | b1 failed the aggregate comparison, cause unknown |
| C reserves capacity without changing the membership predicate | Proved | Both sets still insert the same inputs in the same order with the same comparer. UnionWith inserts each original set entry into an empty reference-identity set. This only proves membership for fixed inputs. |

## Results

Median (range) from passing runs. Delta is C vs stock. Stock includes the later base6 control. Comparisons used -CompareTo base3 for cand1–4 and base6 for cand5, B and C.

| Metric | Stock | A | B | C | Delta |
| --- | --- | --- | --- | --- | --- |
| all.seconds | 161.17 (158.486–169.436) | 167.32 (157.229–168.693) | 158.02 (153.583–159.53) | 159.85 (159.591–160.104) | -0.8% |
| all.tps | 354.88 (337.41–360.21) | 341.25 (339.03–342.9) | 358.92 (353.2–360.14) | 353.07 (341.87–364.28) | -0.5% |
| all.fps | 17.39 (17.17–17.58) | 17.15 (17.08–17.25) | 17.51 (17.42–17.62) | 17.31 (17.23–17.39) | -0.5% |
| all.p99Ms | 111.20 (107–117.99) | 112.99 (109.17–124.74) | 113.33 (112.25–115.97) | 109.45 (108.3–110.61) | -1.6% |
| all.worstMs | 296.73 (289.83–364.66) | 376.89 (223.9–2425.17) | 268.38 (236.61–273.63) | 248.81 (243.35–254.27) | -16.1% |
| all.excessMsPer10kTicks | 0.23 (0–11.311) | 13.29 (0–374.624) | 0.00 (0–0) | 0.00 (0–0) | -100.0% |
| all.over300 | 0.50 (0–1) | 1.00 (0–1) | 0.00 (0–0) | 0.00 (0–0) | -100.0% |
| all.allocatedMB | 9411.75 (9214.7–9510.8) | 8979.30 (8815.2–9150.7) | 8931.50 (8799.8–9043.1) | 8992.75 (8775.2–9210.3) | -4.5% |
| all.peakPrivateMB | 9073.15 (9002.8–9199.5) | 8711.10 (8697.7–8784.6) | 8996.30 (8912.4–9244.5) | 8897.15 (8868.5–8925.8) | -1.9% |
| loadingUpdate.threadMB | 6691.66 (6566.67–6764.05) | 6191.97 (6184.26–6512.11) | 6207.78 (6120.33–6331.26) | 6370.21 (6242.78–6497.64) | -4.8% |
| loadingUpdate.wallMs | 38426.26 (37870.5–40642.73) | 39528.44 (38896.07–41298.31) | 37057.19 (36904.72–38360.39) | 38773.93 (38217.92–39329.93) | 0.9% |
| post.loadS | 10.38 (10.23–10.43) | 10.44 (10.18–10.83) | 10.42 (10.18–10.75) | 10.18 (10.11–10.25) | -2.0% |
| post.saveS | 1.31 (1.29–1.31) | 1.30 (1.3–1.32) | 1.32 (1.3–1.34) | 1.31 (1.31–1.32) | 0.8% |
| post.tps | 684.30 (675.5–689.1) | 689.60 (687.5–689.9) | 690.40 (648.4–691.3) | 681.60 (674–689.2) | -0.4% |
| post.fps | 220.95 (97.1–235) | 226.80 (61.7–233.6) | 229.80 (215.4–231.2) | 211.15 (198.4–223.9) | -4.4% |
| all.ticks | 57090.00 (56497–57985) | 56728.00 (53654–57845) | 56346.00 (55311–56715) | 56435.50 (54735–58136) | -1.1% |
| all.mined | 543.00 (499–604) | 529.00 (506–605) | 543.00 (484–557) | 502.50 (488–517) | -7.5% |
| recycle.jobs | 76.50 (74–80) | 75.00 (74–76) | 75.00 (73–77) | 77.00 (74–80) | 0.7% |
| split.jobs | 3.00 (3–5) | 3.00 (3–3) | 3.00 (3–3) | 3.00 (3–3) | 0.0% |
| merge.jobs | 3.00 (3–3) | 3.00 (3–3) | 3.00 (3–3) | 3.00 (3–3) | 0.0% |

- Kept C for lower transient allocations. The isolated 11-chunk cell-set and owner build/traversal took 1.177 to 1.017 ms (1.16x), 2770776 to 1817864 bytes, 26 samples of 15 operations each (capacity.txt). Game travel 1.008x, reload 1.020x. No reliable throughput or stall improvement given route variance, external pressure and excluded failures.
- Release build, 45/45 tests and report checks passed. Code count 27967 to 27999 (+0.11%, 29 lines of tests and 3 net production lines). No deletions retained. Logs, CSVs, saves, screenshots, trace, probes, rejected diffs and summary data remain under the evidence directory.
- Final C in-game checks passed 867/867 with zero errors (stream 35, chunks 506, recycle 178, windows 148). Local deployment remains C. No main or Workshop change.
