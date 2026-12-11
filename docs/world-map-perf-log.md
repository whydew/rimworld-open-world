# World map, minimap, fast travel, test speed and FPS (2026-12-11)

User asks (from the request images): (1) testing 100× faster, (2) FPS 100× better, (3) fast travel from the world map instead of the pawn gizmo, (4) world map shows the base (size, wealth, pawns, weather) and individual pawns or groups, and clicking jumps to them, (5) an in-map minimap with pawn locations.

Branch `t3/world-map-pawns-testing-perf`, based on PR #17 (`d491130`, still open) because #17 changes the same recycle/FPS code.

- Baseline numbers: the full suite takes ~35 min plus up to 60 min for `chunks` (m11-suite2 logs); each mode spends ~45 s in the end perf probe. The end probe at 1× gives fps 59 vs vanilla 230 on the same 750² map.
- Split: Gemini (`gemini-4-hydrogen`) builds the parallel test harness; Sol (`gpt-6.2-sol`, medium) builds the world map, fast travel and minimap UI; the orchestrator profiles and fixes FPS. Game access is serialized by the lock directory `C:\Users\15bla\.t3\rimworld-open-world-game.lock`.
- **FPS profiling** (`maintenance/2026-12-11/fps/`, dotnet-trace of the `recycle` mode). Idle FPS already matches vanilla after #17 (229 vs 230); the cost is frames during recycles. 11 of 17 s of recycle work was `BatchRemoval` list scans (47 whole-map list passes per recycle, ~36M group-list entries). A position bounding box now rejects entries before the hash lookup, and `District.RemoveRegion` scans its list once: 1607 → 1205 ms per recycle at 750².
- **Window size setting** (default 11 chunks = 550², 9–15 allowed). Recycle work scales ~cube of width: 550² gives 563 ms per recycle, 0–2 frames over 33 ms per recycle (was ~19), ms/tick 0.65 (was 1.29), private memory 4.5 GB (was 6.3). 450²: 361 ms, 0.44 ms/tick. Evidence `fps/size550`, `fps/size450`, `fps/r4` (750).
- Reproducing the 550-cell failures under `maintenance/2026-12-11/fix550/probe`. The chunk check now reports the coordinates and contents of any gaps in the wrap edge.
- **Chunks:** the probe reproduced two missing walls at (399, 57–58) after recycle 12, both displaced by one restored ship chunk. Lift and reseal the affected neighboring edge slots when restoring snapshots during recycle or handover.
- **Player:** the x seam coincided with the wrap edge at 550, and the fixture's teleport triggered a recycle and split during the x walk. Move the wrap edge clear before preparing the lanes, then hold window geometry steady for both walks.
- **Loader:** when the fixed window owns the loader's neighboring chunk, the traveling group can approach only to two chunks away. Keep fixed-window merge range at least two and walk an owned lane up to that boundary.
- **550 verification:** `fix550/run-550` passed chunks (477 checks) and player (134). Loader passed in that suite and with the final fixture in `fix550/loader-recheck-550` (83). All three had zero failures and errors, and the loader merged when a colonist reached within two chunks.
- **750 loader fixture:** the first 750 run merged but sampled ownership and hashes before the save hook flushed an in-progress recycle. Wait while paused for loading to finish before taking the comparison hashes or saving.
- **750 verification:** `fix550/run-750` passed chunks (615 checks) and player (130). `fix550/loader-recheck-750` passed loader (89), including both save/load comparisons and the walk-back merge. All three had zero failures and errors.
