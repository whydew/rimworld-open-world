# Movement streaming and render distance

- Inspected Window.RecycleSteps, BatchRemoval and docs/fog-flicker-fps-log.md. The existing slider offers four widths (450-750 cells), and repeating whole-map removal scans for smaller chunks could worsen movement stalls.
- Above 750, ChunkStore.ExposeData needs a versioned coordinate stride. Preserve the old default of 15 slots in Window.ExposeData for saves that omitted it.
- Confirmed compatible 50x50 saves and new-window simulation distance. Added 150-cell generation, restore and void batches, separate edge phases, 350-950 widths in increments of 50, and per-window group thresholds.
- Isolated RimWorld copy in maintenance/2026-12-11/stream. Initial 750 recycle perf passed before/after (178/180 checks), 350 recycle passed 132. Loader fixture reached past the smallest window, so it now recycles before teleporting.
- 350 loader exposed an edge deadlock. Recentering one chunk on approach allows the fixed loader to merge. Rerun passed 91 checks, including ownership and hashes after reload.
- 400 recycle passed 138. At 550, chunks passed 460 and seam passed 31. At 950, recycle passed 205 including saved wrap coordinates (private memory 8578 MB, 245 TPS during a concurrent run).
- Final 750 recycle passed 181/0/0 with 225,000 cells in 1,530 steps. Across 12 recycles, frames over 33.4 ms fell from 212/753 to 102/992 and worst measured loading hitch from 111.44 to 73.19 ms. Whole-map list removal remains atomic.
- Separate ultrafast phase measured 700 vs 611 TPS and private memory 6333 vs 6533 MB, one run each. Test copy and caches removed, logs, saves and screenshots retained in maintenance/2026-12-11/stream (before and final for the comparison).
- PR integration rebased onto 62a685d. Retained the invisible wrap edge and frozen terrain from #20, replaced the old wall-stash assertion with a stored-cell comparison, and launched 350 loader, 550 chunks and 950 recycle against the deployed DLL.
- Integrated build passed all 773 checks with zero errors (loader 91, chunks 477, recycle 205). Evidence in maintenance/2026-12-11/stream-pr. The earlier 750 performance comparison predates the fog-of-war merge.
