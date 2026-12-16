# Open World Performance & Memory Optimization Log

## Baseline (`origin/main` @ `4a5098a`)
- Run: `maintenance/2026-12-15/step0-measurement/before/expedition.csv` (`518/0/0` checks).
- `all.seconds=331.307`, `all.ticks=47060`, `all.tps=142.04`, `all.fps=16.06`, `all.p99Ms=110.68`, `all.worstMs=320.90`, `all.over300=1`, `all.excessMsPer10kTicks=4.441`.
- `all.allocatedMB=10336.7`, `all.peakManagedMB=5073.9`, `all.peakPrivateMB=9504.2`, `all.gen2=4`, `all.gcPauseMs=9136.64`.
- `simulation=232906.57 ms` (70.3% of travel), `loadingUpdate=48380.06 ms`, `mapUpdate=16095.30 ms`, `post.saveS=4.11 s`, `post.loadS=18.67 s`.

## PR 1 — Step 0: Pure Measurement & Doc Conflict Fix (`t3/perf-step0-measurement`)
- Removed leftover merge-conflict marker (`>>>>>>> 9a8f66b`) at `docs/expedition-benchmark.md`.
- Added external machine memory gate (`expedition machineMemory` & `expedition memoryGate`) in `Source/ExpeditionMetrics.cs` and `-RequireCleanMachine` in `Tools/compare-expedition.ps1` (verified via `Tools/test-expedition-report.ps1`).
- Isolated `Windows.CheckOwnership()` (`376.35 ms`, `14.17 MB` over 106 calls) out of `loadingUpdate`.
- Split `FrozenChunks.OnCaptureCameraPreRender` timings across `frozenTryUpdate` (`661.61 ms`, `279.30 MB`), `frozenDrawSection` (`2976.43 ms`, `1461.69 MB`), `frozenCullPrepare` (`239.33 ms`, `0.00 MB`), and `frozenDrawDynamic` (`21.84 ms`, `0.16 MB`); verified `lastViewRectGetFrame == Time.frameCount` held (`overrideActive=True`, `cullRect=(498,48,549,101)`, `drawn=1` of `477`).
- Fixed `TimingSample.Stop` (`Source/Loading.cs`, `Source/WindowMeshWork.cs`) to subtract only Gen2 pause durations (via `GCMemoryInfo.PauseDurations`) when `gen2 > 0`, leaving Gen0/Gen1 pauses attributed to the step, and reported `gen2PauseMs` transparently alongside `gcPauseMs`.
- Profiled `simulation` (`233.90 s` wall) by category across 4 maps (`simTotal`):
  - `animals`: **`107,336.66 ms`** (`405.70 MB`) — 45.9% of `simulation`, peaking at `1,069` live wild animals across 4 windows and `1,196` stored animals across `559` snapshots (`2.14`–`2.96` animals/chunk). `WildAnimalSpawner.DesiredTotalAnimalWeight` scales with `map.Area = 302,500` even on `chunks=7` split windows and ignores stored snapshot animals.
  - `plants`: `31,190.73 ms` (`6.96 MB`).
  - `environment` (`MapPostTick`): `26,759.65 ms` (`60.86 MB`), including `steadyEnv=16,163.67 ms`, `wildPlant=3,205.90 ms`, `power=1,405.79 ms`, `wildAnimal=53.16 ms`.
  - `colonists`: `20,019.62 ms` (`184.78 MB`).
  - `mapPre`: `15,611.26 ms` (`184.27 MB`).
  - `buildings`: `7,704.73 ms` (`60.39 MB`), `other`: `2,560.28 ms` (`5.22 MB`), `worldTick`: `5,787.88 ms` (`15.24 MB`).
- Release `expedition` run (`maintenance/2026-12-15/step0-measurement/after/expedition.csv` vs `before`): passed `538/0/0` (`all.seconds=333.492`, `all.tps=134.25`, `all.fps=15.92`, `all.p99Ms=124.02`, `all.over300=1`, `all.excessMsPer10kTicks=8.520`, `all.peakPrivateMB=9673.9`, `clean=True`, `externalMB=15621.1`, `peakLoadMB=24214.4`).

## PR 2 — Step 1: Shrink Stored Chunks & `ChunkStore` O(1) Index (`t3/perf-step1-shrink-chunks`)
- Added O(1) `(X, Z)` dictionary index (`ChunkStore.IndexEnabled`, `snapshotLookup`, `SnapshotVersion`, O(1) swap-remove in `Take`) and updated `CylinderRender.ComputeCameraBounds` (cached per `(store, SnapshotVersion, centerX)`), `Landmarks.Generated`, and `Windows.CheckOwnership`.
- Packed unmodified wild plants (`PackedPlant`: 20 B/plant — `Growth`, `Age`, `UnlitTicks`, `MadeLeaflessTick`; `sown` plants left unpacked) and mineable rocks (`PackedRock`: 7 B/rock — `PaintColorDef`, `canChangeTerrainOnDestroyed`) into compact value-type arrays (`ChunkSnapshot.PackThingsEnabled`), applying `CompressibilityDecider`-style exclusions (designations, reservations, job targets, projectiles, caravan form lords, transporters, selected objects).
- Replaced the 2,500-entry `List<IntVec3> Cells` with `(OriginX, OriginZ, CellCount)` + zero-alloc `CellCollection` view for standard 50x50 slot chunks (`cellStride`/`Rebase`-safe, retaining `customCells` only for non-rectangular lists), using `Rand.PushState(0)` on restore to prevent RNG drift.
- Updated `CatchUp.Apply` for packed plants, `FrozenChunks.BuildFallbackTexture` for packed rocks, and `SelfTest` (`Catchup` sown crop/wild death checks + `TestLegacySnapshotRoundTrip` in `Chunks` + `perf storeHeap` measurement).
- Audited `cachedThings`/`cachedGrids`: after packing plants/rocks out of `Things`, total retained heap for `576` stored snapshots (including `cachedThings` + `cachedGrids` + `Grids` + `PackedPlants` + `PackedRocks` + `Things`) measured **`79.9 MB` (`0.139 MB/chunk`)**, beating the `<= 0.3 MB/chunk` target while keeping `saveS` nearly 2x faster (`2.38 s` vs `4.61 s`).
- Diagnostic `-openWorldLeakScan` also uncovered that `Building_SteamGeyser.spraySustainer` (vanilla omits `DeSpawn` override) retains a `TargetInfo` pointing to removed split `Map`s (`1, 2, 3`) inside `ChunkSnapshot.Things` (logged for cleanup in PR 6).
- Verification:
  - Legacy `origin/main` `.rws` save (`autosave` on `OpenWorld_perf_expedition.rws`): `14/0/0` (`clean=True`, `fileMB=126.13`, `save=1.78 s`).
  - Functional `-NoPerf` suite (`chunks,catchup,windows,recycle,travel`): `541/0/0`, `186/0/0`, `163/0/0`, `178/0/0`, `96/0/0` (`all clean=True`), `perf snapshotKB=19.4`.
  - Release `expedition` (`maintenance/2026-12-15/step1-shrink-chunks/after`): `532/0/0`, `all.seconds=291.94`, `all.tps=181.97` (`+35.55%`), `all.p99Ms=111.82`, `all.over300=1`, `all.excessMsPer10kTicks=11.723`, `all.peakPrivateMB=10223.9`, `post.saveS=2.39 s`, `post.loadS=10.93 s`, `post.saveMB=98.02`, `perChunkMB=0.139` (`576` snapshots = `79.9 MB`).

## PR 3 — Step 2a: Animal Spawner & Simulation Category Fixes (`t3/perf-step2a-sim-fixes`)
- `Source/VoidEnvironment.cs`: added `VoidEnvironment.Enabled` toggle with cached `VoidTerrain` lookup, skipping `SteadyEnvironmentEffects.DoCellSteadyEffects`, `TempTerrainManager.DoCellSteadyEffects`, `WildPlantSpawner.GetDesiredPlantsCountAt`, and `WildPlantSpawner.CanRegrowAt` on `OpenWorld_Void` cells.
- `Source/SimulationPerformance.cs`:
  - Added `WildAnimalScalingEnabled` toggle scaling `WildAnimalSpawner.DesiredTotalAnimalWeight` by live non-void chunk ratio (`LiveChunks(w) * 2500 / map.Area`) and skipping `WildAnimalSpawnerTick` when `LiveChunks(w) == 0`. Note: initial ~2.2 wild animals/chunk are generated at chunk creation (`ChunkGenerator.GenerateAnimals`), so active multi-window routes still hold ~1,075 live animals across 484 live chunks (`animalsMs=88,464 ms`, `plantsMs=28,468 ms` = ~59.7% of `simulation`), directly motivating Step 2b (slot dormancy) in PR 6.
  - Added `PlantMatureSkipEnabled` toggle (`Plant.TickLong` transpiler skipping `PlantUtility.GrowthSeasonNow` when `LifeStage != PlantLifeStage.Growing`).
- Verification:
  - Functional `-NoPerf` checks (`catchup,windows`): `186/0/0`, `154/0/0` (`clean=True`).
  - Release `expedition` (`maintenance/2026-12-15/step2a-sim-fixes/after` vs `step1-shrink-chunks/after`): `526/0/0` (`clean=True`, `externalMB=16471.5`, `peakLoadMB=25170.2`, `highExternalLoad=False`).
  - Deltas: `all.seconds=281.588` (`-3.55%`), `all.excessMsPer10kTicks=0.000` (`-100%`), `all.over300=0` (`-100%`), `all.worstMs=286.12` (`-21.02%`), `all.p99Ms=105.83` (`-5.36%`), `all.peakPrivateMB=9964.9` (`-259 MB`), `post.hitchWorstFrameMs=231.18` (`-36.19%`), `perChunkMB=0.139` (`573` snapshots = `79.8 MB`, `535` frozen = `17.9 MB`).
  - Simulation breakdown (`simTotal` over `141,061` mapTicks): `simulation=195.91 s`, `animals=88.46 s`, `plants=28.47 s`, `env=22.14 s` (`steadyEnv=14.03 s`), `colonists=16.16 s`, `mapPre=13.61 s`, `buildings=6.22 s`, `wildSpawns=5`.

## PR 4 — Step 3: Bulk Rock Spawn / Despawn (`t3/perf-step3-bulk-rock`)
- Added `Source/BulkRock.cs` (`BulkRock.Enabled` toggle) with cached `ThingListGroupHelper` indices per rock `ThingDef`:
  - `BulkRock.DespawnBatchSteps`: fast-despawns single-cell unmodified/pure natural rock `Mineable` buildings alongside `purePlants` in `UnloadManySteps`, directly updating `thingGrid`, `edificeGrid`, `coverGrid`, `linkGrid`, `glowGrid`, border `RegionListersUpdater`/`RegionDirtyer`, `reachability`, `exitMapGrid`, and chunk section dirtying without `Thing.DeSpawn`/`Building.DeSpawn` per-rock overhead.
  - `BulkRock.RestoreRocksSteps`: instantiates `Mineable` directly without `ThingMaker` + `Rand` calls and populates `spawnedThings`, `listerThings`, `thingGrid`, `edificeGrid`, `coverGrid`, `linkGrid`, `glowGrid`, `snowGrid`/`sandGrid`, `pathing`, border regions, and section dirty flags in sliced batches with `GenSpawn` fallback for non-pure or occupied cells.
- Verification:
  - Functional `-NoPerf` suite: `chunks` (`541/0/0`), `catchup` (`186/0/0`), `windows` (`148/0/0`), `recycle` (`178/0/0`), `travel` (`97/0/0`), all `clean=True`.
  - Release `expedition` (`maintenance/2026-12-15/step3-bulk-rock/after` vs `step2a-sim-fixes/after`): `521/0/0` (`clean=True`, `externalMB=16595.2`, `peakLoadMB=25488.8`, `highExternalLoad=False`).
  - Deltas: `all.tps=176.47` (`+6.76%`), `all.wallMsPerTick=5.667` (`-6.33%`), `all.allocatedMBPer10kTicks=1925.21` (`-15.12%`), `all.p95Ms=81.63` (`-3.56%`), `all.p99Ms=103.68` (`-2.03%`), `all.peakManagedMB=5076.7` (`-259.8 MB`), `post.saveS=1.30 s` (`-42.48%`), `perChunkMB=0.140` (`573` snapshots = `80.0 MB`).

## PR 5 — Step 4: `FrozenChunks` Overhaul (`t3/perf-step4-frozen-chunks`)
- `Source/FrozenChunks.cs`, `Source/Window.cs`, `Source/WindowJobs.cs`, `Source/Windows.cs`, `Source/CatchUp.cs`, `Source/CatchUpRules.cs`, `Source/BorderFogDrawer.cs`:
  - Added `ContentVersioningEnabled` toggle: tracks per-slot `slotContentVersions` (bumped on `MapDrawer.MapMeshDirty`, preserved across clean restores/handovers when `CatchUp.LastChangedVisuals == false`) and skips recapturing unchanged chunks (`598` captures vs `703`; `frozenImages replaced=100` vs `146`).
  - Added `FrozenTile.FormatVersion` (`CurrentFormatVersion = 1`) + `PreGreyEnabled` toggle: applies AoE2 fog greying directly in RGBA bytes before JPEG encoding (`FormatVersion = 1`) while preserving `ApplyGreyOvertone` decode for legacy saves (`FormatVersion = 0`).
  - Added `PoolTexturesEnabled` toggle: pools `Texture2D`, `Material`, and `1 MB` RGBA pixel buffers across `InvalidateTile` and LRU evictions.
  - Added `AsyncEncodeEnabled` toggle: offloads greying + `stb.dll` (`stbi_write_jpg_to_func`) JPEG encoding onto a single dedicated background worker thread behind monotonic chunk version stamps, draining on the main thread in `GetMaterial`/`BorderFogDrawer.Draw` and flushing synchronously before `ChunkStore.ExposeData` (`Scribe.mode == Saving`) and `ClearCache`.
- Verification:
  - `chunks` (`541/0/0`), `autosave` on legacy `origin/main` `.rws` (`14/0/0`, `clean=True`), `stream` (`bulk frozen image matches vanilla readback byte for byte` and `private frozen readback uses reusable pixels` passed, 6/6 strips ready `-818` to `-2897 ms` early; pre-existing `no fog frontier or pending slots` 1 failure unchanged).
  - Release `expedition` (`maintenance/2026-12-15/step4-frozen-chunks/after` vs `step3-bulk-rock/after`): `525/0/0` (`clean=True`, `externalMB=16553.2`, `peakLoadMB=26126.0`, `highExternalLoad=False`).
  - Deltas: **`frozenJpg=5.13 ms / 0.00 MB`** (down from `2,279.38 ms / 102.86 MB`, `-99.8%`), `frozenRead=271.86 ms` (from `458.89 ms`), `frozenMB=10.4 MB` (from `17.7 MB`), `all.excessMsPer10kTicks=0.000` (`over300=0`, `worstMs=260.20`), `all.allocatedMB=9922.9` (`-487.5 MB`), `all.peakPrivateMB=9971.1`, `post.saveMB=88.36 MB`, `post.hitchWorstFrameMs=248.42` (`-34.5%`).

## PR 6 — Step 2b (Slot Dormancy) & Step 5 (GC Tuning, Per-Frame Hygiene & Leak Fix) (`t3/perf-step5-dormancy-gc`)
- Triggered Step 2b cleanly per Step 1+3 `simTotal` data showing `animals` + `plants` consumed ~61% of `simulation`.
- `Source/Dormancy.cs`:
  - Added `Dormancy.Enabled` / `AnimalThrottleEnabled` / `PlantThrottleEnabled` toggles: keeps a 5x5 chunk (`ActiveRadius = 2`) neighborhood around every player pawn, job target, hostile target, colony home zone, and current camera view at 1:1 tick rate, while throttling uninvolved outer wild animals (`1/10` tick cadence aligned with `250`/`2000` hash intervals) and wild plants (`1/5` `TickLong` cadence).
  - Added `Dormancy.GeyserLeakFixEnabled` toggle calling `Building_SteamGeyser.EndSpray` on `Thing.DeSpawn`, clearing the `TargetInfo.mapInt` reference that pinned closed split maps (`removedMaps alive=0` in `windows` and `travel`; down from `alive=3` to `alive=0-1`).
- `Source/GcTuning.cs` & `Source/Loading.cs`: added `GcTuning.Enabled` / `UseThresholdGuard` toggles restoring `Interactive` GC latency if machine load hits 88% of threshold and firing non-blocking `GC.Collect(2, GCCollectionMode.Forced, blocking: false)` during idle frames when load exceeds 82%.
- Per-frame allocation hygiene:
  - `Source/BorderFogDrawer.cs`: reused `static Vis[] visGrid` across frames instead of allocating per frame.
  - `Source/Windows.cs` (`Windows.AllCacheEnabled`): cached `Windows.All` list keyed by live map/window IDs.
  - `Source/Window.cs` (`Window.GroupCacheEnabled`): cached `Window.Group` per `(tick, frame, AllPawnsSpawned.Count)`.
  - `Source/CylinderRender.cs`: switched `ActiveWindow` to O(1) `Windows.TryGetInitialized`.
- Verification:
  - Functional `-NoPerf` suite: `chunks` (`541/0/0`), `catchup` (`186/0/0`), `windows` (`148/0/0`, `removedMaps alive=0`), `recycle` (`178/0/0`), `travel` (`97/0/0`, `tps=875.8`, `removedMaps alive=0`), plus `Tools/test-expedition-report.ps1` passed.
  - 3 clean Release `expedition` runs (`maintenance/2026-12-15/step5-dormancy-gc/run1..run3`, all `clean=True`):
    - **Run 1**: `527/0/0`, `all.seconds=232.586` (`tps=208.77`), `excessMsPer10kTicks=0.000`, `over300=0`, `worstMs=256.78`, `gen2=7` (`gen2PauseMs=10.00`), `peakManagedMB=4702.4`, `peakPrivateMB=9461.1`, `perChunkMB=0.138` (`plantsMs=10.94 s`, `animalsMs=61.07 s`).
    - **Run 2**: `527/0/0`, `all.seconds=218.987` (`tps=211.51`), `excessMsPer10kTicks=0.000`, `over300=0`, `worstMs=289.50`, `gen2=7` (`gen2PauseMs=9.56`), `peakManagedMB=4967.9`, `peakPrivateMB=9303.5`, `perChunkMB=0.137` (`plantsMs=8.91 s`, `animalsMs=56.69 s`).
    - **Run 3**: `536/0/0`, `all.seconds=243.645` (`tps=223.58`), `excessMsPer10kTicks=1.159`, `over300=1`, `worstMs=306.31`, `gen2=8` (`gen2PauseMs=11.26`), `peakManagedMB=5223.6`, `peakPrivateMB=9524.0`, `perChunkMB=0.138` (`plantsMs=12.76 s`, `animalsMs=63.74 s`).
  - Roadmap targets vs final 3-run summary (vs `origin/main` `4a5098a` & PR #58):
    - **Clean-machine gate**: `3/3 clean=True` (`highLoadGen2=0`).
    - **0 full-blocking Gen2s**: Achieved across all 3 runs (`9.56–11.26 ms` total background Gen2 pause across 7–8 Gen2s; down from `1,978 ms` & `1,528 ms`).
    - **`over300 <= 1`**: `0`, `0`, `1` (median `0`).
    - **`excessMsPer10kTicks <= 55 ms`**: `0.000`, `0.000`, `1.159` (**median `0.000 ms`**, down from `555.26 ms` in PR #58).
    - **`<= 0.3 MB` / stored chunk**: **`0.137–0.138 MB/chunk`** (down from `~2.3 MB/chunk`), `post.saveMB` `130.78 -> 86.53–87.86 MB`, travel TPS `142.04 -> 208.77–223.58 TPS` (`-33.9%` travel duration on Run 2).
