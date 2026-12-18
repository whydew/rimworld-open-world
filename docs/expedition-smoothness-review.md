# Expedition smoothness review · 2026-12-15

## Evidence

Replayed the existing visible Release expedition on this branch's starting revision, 0f01d9d. Another worktree was driving RimWorld. No game changes or candidate runs. Evidence lives in sibling worktree t3-88d78df7-8fdbc1a07f990333 under maintenance/2026-12-15/merge-open-prs/. Each row uses that directory's expedition.csv (After column) and expedition/Player-expedition-550.log.

| Run | Revision | Checks passed | Travel frames >300 ms | Entire log's slowframe lines | Worst travel frame |
|---|---|---:|---:|---:|---:|
| 01-after-pr57 | 120aff5 | 513 | 5 | 1 | 4498 ms |
| 02-after-pr48 | abc6a2c | 553 | 5 | 1 | 4588 ms |
| 03-after-pr50 | 0f01d9d | 519 | 7 | 4 | 2874 ms |

All three had zero failures and errors. The columns measure different scopes. Six lines are an upper bound on coverage of 17 travel stalls. No frame IDs allow an exact join. Reproduce from each run directory in PowerShell.

```powershell
$log = Get-Content expedition/Player-expedition-550.log
$log | Select-String 'metrics scope=all |perf slowframe |DONE mode=expedition'
```

On 0f01d9d the return leg took 152.47 s with six stalls and 11.20 s of GC pauses despite allocating 4454 MB. Outbound took 125.35 s with one stall, 5.28 s of pauses and 8374 MB allocated. Investigate what survives into the return and what gets released during merges. Allocation volume alone would direct attention to outbound.

Against abc6a2c, travel time fell 29.6% while ticks fell 27.9%, TPS rose 2.46% and p99 worsened 3.84%. These are different routes in practice. Avoid attributing the elapsed gain to a faster engine.

## First experiment

1. In Source/ExpeditionMetrics.cs record each interval over 300 ms in a preallocated buffer. Include frame range, ticks, view, leg, live window count, allocation delta, GC pause delta and Gen2 count. Flush after travel. Join operation marks by frame range, preserving unknown, script and long-event intervals. Source/Perf/PerfProbe.cs only logs marked, eligible frames. Keep its narrower attribution and Source/Loading.cs's CPU checks intact.
2. Require one record per over300 interval and reproduction of worstMs within rounding. Test an unmarked gap and a frame with both merge and handover. Count each once. Replay the logs above as negative controls for missing coverage.
3. Score total seconds above the 300 ms allowance, sum(max(0, frameMs - 300)) per 10,000 travel ticks. Also report counts, worst, p50/p99, TPS, route ticks, mined work, jobs and peak private memory. Historical aggregates cannot reconstruct excess time. Establish a fresh instrumented baseline before claiming a reduction.
4. Target 90% less excess time at equivalent work. Use at least three serial clean paired Release runs with identical settings and -CompareTo, compare medians and inspect individual outliers. Reject gains bought by lost work, worse throughput or deferred stalls on camera switches. Add a fixed-work normal-speed camera replay with the same four windows to measure everyday responsiveness separately.

## Where to look next

- Four tagged stalls on 0f01d9d totaled 7478.4 ms, including 6498.1 ms of GC pause. Two occurred during recycle and two during merge/handover. Correlation identifies where the pause landed. Sample live heap after collections, memory pressure, retained snapshots, pending mesh releases and bytes per chunk across split, return and merge before assigning cause.
- Separate the cost of FrozenChunks.Capture (render, readback, JPEG) from ChunkSnapshot capture and restore. Count repeat captures of unchanged visible content. If common, test reusing only proven-current images. Verify fog, buildings, camera revisits and save/load against fresh captures. Never skip authoritative snapshots.
- Median frame time was 57.07 ms. Even removing all 16.47 s of recorded GC pauses from 277.82 s leaves about 261 s. For steady frames, measure ticks per update, simulation CPU by window, loading and drawing together. Loading.Patch_StreamingBudget allows roughly 45 ms for ordinary ultrafast ticks, 29 ms during default streaming, with separate 12/18 ms recycle/split slices. Test sharing a deadline after measuring overshoot. Check queue age and TPS to catch starvation.

## Investigation pass

- Rebuilt 0f01d9d Release before edits. SHA-256 32358B8B630634401BBC0046B9562655B2CFECC00F79D0BA3D7349886F2F4AA1 matches 03-after-pr50 above, the clean visible baseline used here while the merge suite occupies the game.
- Added expedition interval, stage, memory and image diagnostics plus a separate normal-speed option. Tools/test-expedition-report.ps1 passed mixed-operation, gap, budget, compatibility and corrupt-report cases.
- Stopped the first isolated launch during setup when two concurrent games started. Excluded it from measurements. Run paths below are relative to maintenance/2026-12-15/smoothness/.
- Replayed copies of the three legacy logs. All stayed readable and all rejected a synthetic zero-excess report missing the recorded 5, 5 and 7 intervals.
- Instrumented 0f01d9d working tree, Release SHA-256 6B3EBB15C7BDE538168734EC77EBD2422618E36EE181AE9217091E9239587A84. Visible standard/expedition.csv vs 03-after-pr50 passed 474/0/0. FPS 16.20 unchanged, TPS 189.77 to 190.37, p99 101.25 to 103.27 ms (+2%), private peak +211.3 MB. Travel -12.04% with ticks -11.76%, 71 vs 74 recycles and 498 vs 464 mined. No speedup claimed.
- Six intervals over 300 ms, 5377.913 ms excess (1155.994 per 10k ticks). The four old slowframe lines missed a 1506 ms long event (11 updates, 883361640 allocated bytes) and 2274 ms mesh interval (2215 ms GC). Both observed blocking Gen2 samples exceeded the 28674.9 MB memory load threshold.
- Same build, normal/expedition.csv (separate workload) passed 523/0/0. Normal speed at destinations sustained 60.19 TPS across 720 ticks, 115.95 FPS, 22.47 ms p99 and 46.48 ms worst. The outbound trip repeated the long event at 1576 ms and 883270608 bytes.
- Added markers at OpenWorldCaravan.Arrive and WorldRenderer.RegenerateLayersIfDirtyInLongEvent after checking CameraJumper and WorldRenderer with ilspycmd. A successful renderer queue call requests GeneratingPlanet.
- Final instrumented 0f01d9d working tree, Release SHA-256 754FA29B0060AE597FE165875EFA047A8BF8FD860B266BD949237667D4B3BB82. Visible planet/expedition.csv vs 03-after-pr50 passed 485/0/0. 189.70 TPS (-0.04%), 16.34 FPS (+0.86%), p99 105.99 ms (+4.68%), private peak +218.4 MB. Ticks -7.76%, travel -7.72%, mined 430 vs 464. Six stalls, 1206.541 ms excess per 10k ticks. Both standard trips used the same baseline DLL and identical settings.

## Findings and next tests

1. At tick 24831, tradeArrival, generatingPlanet and longEvent shared one interval lasting 1530 ms, allocating 885508464 bytes across 11 updates. GC paused for 54 ms. Test staying on the local map for trade with the same negotiator, dialog, purchase and return. Confirm the stall disappears and check first manual world-map open for deferred cost. The interval does not assign all bytes to one method.
2. Tick 14534 ended a 428 to 446 ms interval in every run. TickManagerUpdate took 405, 391 and 410 ms respectively, even though the operation marks differed. Profile that tick first with per-system timings. The source inside the tick is unresolved.
3. The two standard trips each observed two blocking Gen2 samples above the system memory pressure threshold. The initial trip's old slowframe log missed 59% of excess stall time. Reducing pressure and tracking post-collection live memory is a higher priority than tuning timing exemptions.
4. On the final trip frozen rendering and readback allocated 2467 and 630 MB on the main thread versus 92 MB for JPEG encoding. Across the three runs zero of 364 replacement images were byte-identical. Investigate render and readback buffers before caching. Snapshot decode covers grid decoding only.
5. Keep the normal probe separate. It measured stationary groups for approximately 12 seconds and cannot establish normal-speed streaming behavior. The diagnostic target for a 90% reduction from the final run is about 121 ms excess per 10000 ticks. Repeat before adopting a release threshold.

The shared main branch advanced during testing. These measurements apply to the specified worktree base only. Retained clean run logs, CSV reports, hashes and isolated test saves. Removed the temporary game copy.

## Trade arrival and tick investigation

- Runs under maintenance/2026-12-15/arrival-tick/ on RimWorld 1.7.5028 rev893. Baseline before/expedition.csv (0f01d9d plus instrumentation, 754FA29B) passed 530/0/0. Trade queued planet generation in 1483 ms with 882403936 allocated bytes. No >300 ms interval at 14534 this run. Tick 1954 ended a 1904 ms interval.
- Diagnostic trace/ (6BDE9782) used dotnet-trace sampled thread time plus temporary timings on TickManager, World, Map and TickList. At 14534, DoSingleTick 405.15 ms, WorldTick 400.21 ms, WorldPathGridTick 0.00 ms. trace-stack.txt shows 399.8 ms in WorldComponent_LocationGenerator.WorldComponentTick > GenCollection.Count. Treat this profiled run as diagnostic only.
- ilspycmd verified the tick and GenerateLocationForLayer each count tiles by asking whether a matching world object exists. Both predicates scan the object list per tile. Narrowed their inputs to distinct occupied tile indices after matching the layer. No cached game state.
- Trace run passed 572/0/0. Trade selects the spawned negotiator and preserves the vanilla dialog, inventory exchange and arrival flow. The expedition now checks the map and generation marker before its camera driver runs.
- Release 0f01d9d plus fixes SHA-256 7A82EFA9A3754D09F2B33DEAE9CA75A163D91709314AAD039A324FCB80A84942, after/expedition.csv vs before passed 594/0/0. Location count tick 14534 took 2.007 ms. Surface counts matched 0 generated and 455 settlements across 590492 tiles. Orbital counts matched 20 generated and 12 space settlements. No outbound stalls over 300 ms.
- After had 68910 vs 52062 ticks, 11 vs 3 splits and merges. Tick 60000 autosaved (Autosave-1.rws, Autosaver.DoAutosave in Player log), a 5229 ms stall absent from the shorter baseline. FPS -0.68%, TPS -0.34%, p99 +13.59%, excess per 10k ticks -0.23%, private peak -629.2 MB. Repeat to compare similar work.
- normal/ excluded from comparisons (529/3/0). Odyssey TorrentialRainFlood1091233 occupied an unowned void cell on map 3 at (275,0,275), foreign chunk (6154,1347). The same object failed recycle, handover and recycle ownership at 13:35:34 to 13:35:39. Retain the log and save for separate investigation.
- Same Release repeat/expedition.csv vs before passed 516/0/0. Count at 14534 took 2.053 ms, no planet render on purchase and 0 outbound stalls above 300 ms. Same 3 splits and merges, 46862 vs 52062 ticks. FPS +0.12%, TPS -1.54%, p99 +16.55%, excess per 10k ticks -45.35%, private peak -762.4 MB. All 3 remaining severe stalls were return recycles. Both clean standard runs had higher p99.
- Same Release normal-repeat/expedition.csv passed 515/0/0. Count at 14534 took 1.902 ms. Across 720 stationary ticks, 60.12 TPS, 19.07 ms p99, 36.73 ms worst. First intentional planet open took 1338 ms including five frames after travel. Trade avoids that work while the planet view still incurs its first render.
- Tools/test-expedition-report.ps1 and git diff --check passed. Removed isolated game, temporary decompilations and derived profiler files. Retained the raw tick.nettrace, trace-stack.txt, logs, hashes, CSVs and saves including the flood failure.

## Autosave and frozen captures

- Visible Release before/expedition.csv under maintenance/2026-12-15/save-frozen/ (0f01d9d with prior fixes, 7A82EFA9) passed 559/0/0. 53019 ticks, 189.68 TPS, p99 104.60 ms, private peak 11589.3 MB. 630 captures used 2235.06 MiB rendering, 631.02 MiB readback and 92.54 MiB JPEG. Post save 3.58 s.
- New autosave replay uses an isolated copy of arrival-tick/after/expedition/data/Saves/Autosave-1.rws (SHA-256 C7D0C863913295D4B58A47C2C88D92CA3ABBEF9FD1D9CA5F314F77468F51D1D2). save-before passed 20/0/0. 4655.4 ms wall, 2151.7 MiB on the main thread, 559.9 ms GC, 148.19 MiB save. Both windows, 548 stored snapshots and 546 images survived reload.
- Profile-stream passed 33/0/0. Allocation samples attribute 80.1 of 108.7 MiB captured to CameraTextureBaker.TryReadPixels. Verified the source texture argument and single byte array allocation via ilspycmd.
- Implemented four changes (Release SHA-256 AFB0F7A62E14547FB9FF836258863A8322689C40D7593C85051201520725B359): (1) Source/SnapshotSave.cs streams Base64 into XML without re-compressing frozen JPEGs, uses Optimal deflate for grids/cellIndices, and caches compressed ChunkSnapshot blobs in memory across same-version loads and subsequent saves (invalidated on Rebase, RemapBills, AdoptFog, registering non-plant IDs in DevMode); (2) Source/FrozenChunks.cs transpiles CameraTextureBaker.TryReadPixels for scoped readback buffer reuse on captureRt; (3) Source/WindowMeshes.cs skips regenerating empty Sand, Snow, FogOfWar, SunShadows and EdgeShadows section layers on window maps; (4) Source/SelfTest.cs caches CLI flags once.
- save-fourth autosave replay passed 20/0/0 with zero not-deep-saved warnings: 1969.7 ms wall (-57.7%), 435.5 MiB thread allocations (-79.8%), 167.5 ms GC (-70.1%), 147.81 MiB save; all 548 snapshots and 546 JPEGs restored byte-for-byte.
- stream-check2 passed 34/0/0 (all 6 strips clean 920-2436 ms early, reusable readback pixels verified and byte-identical to ReadPixels).
- Visible Release after/expedition.csv vs before passed 580/0/0: 54167 vs 53019 ticks, FPS +2.67%, TPS +7.11% (203.16 vs 189.68), p99 -3.57% (100.87 vs 104.60 ms), over300 2 vs 5 (-60%), excess per 10k ticks -24.03% (555.259 vs 730.882 ms), allocatedMB -15.90% (10345.1 vs 12300.6 MB), peakManagedMB -18.66% (4928.4 vs 6059.3 MB), peakPrivateMB -20.95% (9161.4 vs 11589.3 MB), gen2 6 vs 13, post.saveS 1.16 vs 3.58 s (-67.6%). Per-scope costs: frozenRead 2.00 MiB across 677 captures (vs 631.02 MiB across 630), frozenRender 2026.93 MiB / 7196.59 ms (2.99 MiB/capture vs 3.55), mapUpdate 1606.78 vs 2613.33 MiB, meshRegenerate 2775.86 vs 4873.68 ms. Both remaining >300 ms stalls were FullBlocking Gen2 GC pauses (1978.80 ms and 1528.25 ms).
- Removed isolated game, temporary decompilations, intermediate failed/profile runs and derived trace files; retained clean before/, after/, save-before/, save-fourth/ and stream-check2/ artifacts.

## Blocking Gen2 pauses under memory pressure · 2026-12-18

Cause, with evidence in `maintenance/2026-12-18/gc-stalls/` of worktree `t3-1.0-gc-stalls`:

- In 15 earlier expedition logs (`merge-prs`, `loaded-poteto`), every FullBlocking Gen2 (1.6–2.7 s, 3.4–4.0 GB live) was logged at a machine memory load of 28,356–28,994 MiB. That is 89–91% of physical memory, or 99–101% of the GC's 28,675 MiB high-memory threshold (90% of physical). Runs whose peak load stayed at or below 28,038 MiB had none. A fresh hidden run on 58c013b (`diag-base`, 498/0/0) peaked at 28,038 MiB, with zero blocking Gen2s and over300=0.
- CoreCLR `generation_to_condemn` (`gc.cpp`, release/10.0) does this. When machine load is at or above `high_memory_load_th` (90% by default), a gen1+ GC that may be escalated, and whose estimated gen2 fragmentation reaches min(available, 256 MB) per heap, is raised to a blocking gen2. At ≥97% load a reclaim-space test is used instead. Whether that GC compacts is decided separately. `SustainedLowLatency` does not prevent the escalation. The trace reports it as `Fragmented_Gen2_High_Mem`.
- Hidden expedition with the threshold forced to 70% (`DOTNET_GCHighMemPercent=0x46`, `stress-base`): 28 FullBlocking Gen2s were logged on the travel legs. In the gc-collect trace, 27 are `AllocSmall` + `Fragmented_Gen2_High_Mem` (26 in `SustainedLowLatency`, 1 in `Interactive`). The other is induced: the heap dump's own collection at tick 11031. They land in the same recycle, merge and handover frames as the original stalls, roughly every 1,000–2,500 ticks. Measured pauses: 401 ms at 1.5 GB live, about 720 ms at 3.0 GB, 1.3–1.9 s at 3.3–4.1 GB.

What was tried or ruled out:

- The threshold (`GCHighMemPercent`), `GCConserveMemory` and the total-memory setting are read once at runtime start. A GC hard limit set through `GC.RefreshMemoryLimit` doesn't change how memory load is measured, which stays machine-wide. No runtime-settable knob was found.
- In a throwaway harness under forced high load (1.5 GB live), induced non-blocking (noforce) collections in `SustainedLowLatency` still gave 15 blocking Gen2s in 500 frames. A mixed policy (`LowLatency`, switching to `SustainedLowLatency` only to request each collection) caused 111k gen0 GCs and still ended in a 10 s blocking GC.
- Heap shape. One heap dump at 2.07 GB, taken when the 4 windows were first open, showed ~0.6 GB of vanilla mesh-building lists (`LayerSubMesh` keeps them because lighting and fog layers re-finalize colours only), 134 MB of plants, ~200 MB of thing grids and lists, and ~250 MB of world tiles. No leak stood out. The smallest blocking pause measured was 401 ms at 1.5 GB live, so trimming a few hundred MB would shorten these pauses but would not obviously bring them under 300 ms. Gen2 deaths per recycle were not measured.

Decision: no mod change. In every run studied, the blocking Gen2s needed machine load near the GC's high-memory threshold; on the test machine ~20 GB was used by other processes. A player-side workaround is to start RimWorld with `DOTNET_GCHighMemPercent` set to a higher hex percentage (e.g. `0x60` = 96%), which delays this until the machine is closer to paging. It is untested for players and not recommended by default. `Tools/selftest.ps1 -Mode expedition -Hidden` runs the route without a window for GC and memory checks. Running it with `DOTNET_GCHighMemPercent=0x46` (70%) reproduces the stalls on demand.
