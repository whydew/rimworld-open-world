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
