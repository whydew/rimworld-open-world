# Expedition performance, 2026-12-13

- Started visible Release c4a588b1b353ca98a74b0fb485f82aced2e8fede via Tools/selftest.ps1 -Mode expedition. Run paths below are relative to maintenance/2026-12-13/expedition-100x/. Baseline before/ at 1280x800, 550 cells, 26 colonists, 250 structures.
- Track FPS, TPS, elapsed travel, recycle and split latency separately. First foot view at 03:58:25.848, workforce ready at 03:58:03.325. Check comparator requirements independently.
- before/expedition.csv clean 490/490. 476.584 s, 80958 ticks, 824 mined, 15.57 FPS, 169.87 TPS, p99 103.03 ms, 14100.6 MB private, 72 recycles averaging 2718.8 ms and 3 splits averaging 4535.5 ms wall.
- Comparator negative control no-foot-result.txt rejected the complete log minus only scope=foot. SelfTestExpedition switches every 7.5 s after sampling, so the first foot sample follows 22.5 s. The 4.766 s target cannot yield a complete report at that cadence. No engine floor inferred.
- sample/ is diagnostic only, stopped after collecting dotnet-trace samples. four.txt shows 68.4% DoSingleTick, 15.6% Loading, 8.9% MapUpdate. Verified GenTypes, Pawn_HealthTracker and TickManager with ilspycmd.
- fast/ is c4a588b plus PawnTickPerformance.cs and Loading.cs, DLL 280331D11253D5B8C9500C073057B0BE4AC4A3236E71E9BCDCDEB5765CF5A722. Test direct type flags, empty health list fast path and +6 ms per ultrafast recycle/split update.
- fast/expedition.csv 520/520. 376.741 s (-20.95%), 70656 ticks (-12.7%), 707 mined, TPS 187.55 (+10.4%), FPS 15.30 (-1.7%), p99 107.36 ms (+4.2%), private 13967 MB. Recycle 1697 ms (75), split 2794 ms (3), fill 15.51 ms (825). Merge active 700 vs 683 ms. Post load 17.88 vs 17.70 s.
- paced/ adds a 16 ms reduction in the per-frame tick budget only while streaming at ultrafast. Verified TickManagerUpdate IL constant 45.454544. Release DLL 70FA9B6FE40A11AD801F139EA07E2BDA81978DE0ACE25B00B92F8520D447AADF.
- paced/ excluded. Stopped after 98 s with tick=60000 unchanged despite camera updates, no logged exception. Cause unknown.
- neighbours/ Release BDF6E92745260495FAA39DB95DD48B44B8913AC207CEB7505E13522349D77D9E adds cached wrap edges for fog and connectivity, interior slot shortcut and parity checks in recycle. No change to expedition.
- neighbours/expedition.csv clean 555/555. 346.569 s, 69499 ticks, 702 mined, 16.79 FPS, 200.53 TPS, p99 93.07 ms. Recycle 1283 ms (78), split 2255 ms (3), fill 13.77 ms (858). Merge wall 2189 vs 2007 ms, peak private 14417 vs 14101 MB, post FPS 59.2 vs 221.8. Repeating both builds.
- functional/ serial clean seam 32, recycle 178, chunks 503, windows 159, stream 33. repeat-before/ rebuilt c4a588b with matching SHA256. Testing compact split windows separately from uniform 550.
- Structural trial keeps stable 550 map coordinates. CompactSplits leaves the outer slots void on new close pawn splits, rotates a smaller live strip and saves Margin. Extra Windows assertions cover area and reload. Opt in via OW_EXTRA_ARGS=-openWorldCompactSplits.
- repeat-before/expedition.csv clean 479/479, same DLL. 420.306 s, 90925 ticks, 943 mined, 15.91 FPS, 216.33 TPS, p99 99.51 ms, peak 14222.5 MB. Recycle wall 2771 ms (72), split 4166 ms (3), fill 13.8 ms (792), post FPS 59.3. Use this second baseline for later runs.
- compact-check/ passed 130/130 including live area after reload and every snapshot hash. compact/ uses Release D9BFBAB56378331BC5DD0C633C39834F66DC17387AD10B823FFDA37FE50B34D5. Gemini 4 Hydrogen (high) researching other options in gemini.md.
- compact/expedition.csv 446/446, all three splits used 7 of 11 slots across. 222.044 s, 70562 ticks, 708 mined, 17.32 FPS, 317.78 TPS, p99 85.43 ms, 13614 MB. Mean recycle wall 784 ms (73), split 1245 ms (3), fill active 10.94 ms (519). Post TPS 561.8 vs 567.5. Testing same DLL with setting off in uniform-final/.
- uniform-final/expedition.csv same D9BFBAB5 DLL with compact off. 567/567, 388.240 s, 73804 ticks, 740 mined, 16.65 FPS, 190.10 TPS (-12.1% vs repeat-before), p99 97.19 ms. Recycle 1375 ms (73), split 2514 ms (5), merge 2137 ms (5), fill 15.27 ms (803), peak 14748 MB (+526). Extra two splits and merges.
- Following Gemini proposal for a smaller travel area, testing 5 live chunks across with earlier strip preparation. Keep full map coordinates, all live groups and on-map walking.
- five-check/ rejected return teleport one chunk outside the live area. Reached the edge first and waited for recycle, five-recheck/ 110/110. five/ Release 36B48E1965F0DB52374496AB3B305CB72FF519B25ED6DD414D406369329C6C3A, same seed and home, 5x5 active split area.
- five/expedition.csv clean 446/446. 169.231 s, 65005 ticks, 642 mined, 17.65 FPS, 384.12 TPS, p99 83.81 ms, 13208 MB. Recycle 550 ms (83), split 976 ms (3), merge 1307 ms (3), fill active 10.20 ms (427). Repeating.
- five-repeat/expedition.csv same Release 458/458. 173.916 s, 65689 ticks, 668 mined, 17.44 FPS, 377.71 TPS, p99 83.40 ms, 13043 MB. Mean recycle 539 ms (84), split 890 ms (3), merge 1316 ms (3), fill active 10.44 ms (432).
- default-check/expedition.csv final DLL, compact off 625/625. 412.123 s, 82540 ticks, 877 mined, 16.72 FPS, 200.28 TPS (-7.4% vs repeat baseline), p99 96.66 ms, peak 14669.5 MB (+447). Recycle 1321 ms (74), fill 14.29 ms (814). Foot pair separated on return, nine splits and merges vs three, mean 2098/1273 ms. Post save/load 3.58/16.91 s vs 3.52/16.71 s.
- Final functional results with compact enabled, even/ windows 500 passed 94. final-tests/ seam 32, recycle 178, chunks 468, stream 33, loader 84 clean. Caravan order ended before a split at 60 s, no compact window created. Unchanged caravan-repeat/ passed 64/64 including pack cargo and return. Cause of first failure unresolved.

## Initial compact result

Two-run medians of before + repeat-before vs five + five-repeat, per-job means within each run. Release hashes 6676B813 and 36B48E19. Run `python report.py five five-repeat` in the evidence directory to regenerate this comparison.

| Metric | Baseline | Compact | Speedup |
|---|---:|---:|---:|
| Travel FPS | 15.74 | 17.55 | 1.11x |
| Travel TPS | 193.10 | 380.92 | 1.97x |
| Travel seconds | 448.445 | 171.574 | 2.61x |
| Active fill ms per chunk | 15.04 | 10.32 | 1.46x |
| Recycle wall ms per strip | 2745 | 544 | 5.04x |
| Split wall ms per window | 4351 | 933 | 4.66x |

- 100x unmet. Compact is opt-in. The home map stays 550 square. Each of three travel maps simulates 25 of 121 chunks. Median ticks fell 85942 to 65347, mined blocks 884 to 655, fills 792 to 430. Trip and loading gains include less work. No universal engine or hardware limit established.
- Kept test saves, captures, logs, reports, timing summaries and Gemini notes. Removed staged builds, temporary source copies, cache directories, decompiler output and trace intermediates.

## Frame cost investigation

- Confirmed live 36B48E19 matches five/ and five-repeat/. timing-src/ adds Stopwatch probes to a copy of this build. timing/ records inclusive mean ms per frame over 150 frames for 12 operations.
- timing/expedition.csv DLL 8B2B614C 507/507, 178.547 s, 367.98 TPS, 17.71 FPS. frames.py timing reports 1950 four-map frames (inclusive): 56.75 ms average, 26.4 ms TickList, 5.34 ms environment, 2.84 ms pathfinder. timing-light/ 628D6DD2 tests void terrain and <=16 cell inline path batches.
- timing-light/expedition.csv 475/475, 176.019 s (-1.4%), 373.63 TPS (+1.5%), 17.48 FPS (-1.3%), 65766 ticks, 676 mined, peak 13022 MB. Four-map pathfinder 154 to 138 us/tick, environment 290 to 242 us/tick. responsive/ 844891506B8146706AD748C39B95A42144F9059EDFE87EA174BE86467A7FA0D4 removes probes and tests 24 ms tick budget (14 ms during streaming) on ultrafast while compact windows exist.
- responsive/expedition.csv 501/501, 178.6 s (+2.7% vs five-repeat), 67000 ticks, 648 mined, 375.14 TPS (-0.7%), 26.14 FPS (+49.9%), p99 74.66 ms, peak 13402 MB (+359). Mean recycle 429 ms (87), split 731 ms (3). live-mesh/ A4032DF02ED13030B02AD11CC8ADB707B169C61DCA26A68DC6BE8D096538745A skips background warming of empty compact sections without clearing dirty flags.
- live-mesh/expedition.csv passed 552/552. Extra split activity, 208.275 s, 70090 ticks, 25.97 FPS, 336.53 TPS, p99 73.03 ms, worst 3041 ms and 6575 ms GC pauses. Testing 20/6 ms tick budgets with a companion distance guard in swift/.
- swift/expedition.csv DLL 5717DF7099A474B9F343697F85B6E168536028C123FEF38064F6B89625EF1F3A passed 477/477, 175.514 s, 62047 ticks, 637 mined, 30.27 FPS, 353.52 TPS (-5.8% vs responsive), p99 73.70 ms, 12384 MB. Mean recycle 345 ms (88), split 768 ms (3), fill 10.35 ms (452). Repeating in swift-repeat/.
- swift-repeat/expedition.csv matching build passed 510/510, 196.349 s, 66771 ticks, 678 mined, 30.38 FPS, 340.06 TPS, p99 71.17 ms, 12143 MB. Mean recycle 361 ms (88), split 720 ms (3), fill 10.69 ms (470). swift-full/ repeats the baseline settings.

## Release 5717DF70 results

- swift-full/expedition.csv passed 544/544. Full area, 339.448 s, 70107 ticks, 688 mined, 16.80 FPS, 206.53 TPS, p99 93.05 ms. Peak private +89 MB vs baseline median. Mean merge wall +14.6% and TPS -4.5% vs the faster baseline run.
- For runs.csv use python report.py in the evidence directory. Baseline = before and repeat-before (c4a588b, DLL 6676B813). Full = swift-full (one run). Compact = swift and swift-repeat. Per-job means within a run, then medians. Both new configurations used the same Release DLL and unmodified expedition.

| Travel metric | Baseline | Full | Compact | Compact speedup |
|---|---:|---:|---:|---:|
| FPS | 15.74 | 16.80 | 30.325 | 1.93× |
| TPS | 193.10 | 206.53 | 346.79 | 1.80× |
| Seconds | 448.445 | 339.448 | 185.932 | 2.41× |
| Frame p99 ms | 101.27 | 93.05 | 72.44 | 1.40× |
| Active fill ms/chunk | 15.038 | 13.19 | 10.52 | 1.43× |
| Recycle wall ms/strip | 2745 | 1252 | 353 | 7.77× |
| Split wall ms/window | 4351 | 2489 | 744 | 5.85× |
| Merge wall ms/window | 1989 | 2279 | 1252 | 1.59× |

- Compact trades 9% TPS vs five/five-repeat for 73% more FPS. Travel takes 8.4% longer than that earlier compact build. Against baseline, median ticks fell 85942 to 64409, mined 884 to 658, fills 792 to 461, recycles rose 72 to 88. Post-merge FPS varied from 59.3 to 221.8 even on baseline. Compact post FPS 59.7.
- First foot view after workforce setup measured at 22.524, 22.550, 22.542, 22.541 and 22.563 s in before, repeat-before, swift, swift-repeat and swift-full. The comparator requires this view (no-foot-result.txt). A 4.484 s trip would have incomplete camera coverage. No hardware floor measured. No metric reached 100×.
- Removed temporary diagnostic build, decompiled files and generated caches. Retained Timers.cs.txt, frames.py, Gemini notes, benchmark logs, reports, saves and captures in the evidence directory.
- swift-tests/ serial compact suite passed 1033/1033 with zero errors. Windows 110, caravan 57, stream 33, chunks 539, seam 32, recycle 178 and loader 84.
- settings-ui/ passed 71/71. Verified Compact travel windows appears unchecked in ui/data/Screenshots/owtest_ui_settings.png. Settings use compactSplits, while each saved window keeps its own inactiveMargin.
