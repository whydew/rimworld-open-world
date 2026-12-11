# Self-test speed log

1. Probed `-savedatafolder`, `-logFile`, and multi-instance launch on RimWorld 1.7.5005 (Waylith): multiple `RimWorld.exe` processes run concurrently, `-savedatafolder` relocates `Config/`, `Saves/`, `Screenshots/`, and `ShaderCache/`, while `Waylith.Logging.FileLog` always writes `Player.log` to `AppData\LocalLow\...\Logs\Player.log` (ignoring `-logFile`).
2. Added `-openWorldLog=<path>` (Harmony postfix on `Waylith.Logging.FileLog:Write`) and `-openWorldNoPerf` (skips `PerfProbe.Summary` and shortens non-asserted idle/sampling waits in `SelfTest.cs`, `SelfTestFidelity.cs`, `SelfTestLoader.cs`, `SelfTestTravel.cs`, and `SelfTestWindows.cs`), plus `InitLog` in `Window.cs`.
3. Rewrote [Tools/selftest.ps1](../Tools/selftest.ps1) to seed isolated per-mode data folders under `maintenance/<date>/<run>/<mode>/data` (never modifying the user's `ModsConfig.xml`), added `-Modes`, `-Parallel` (default `min(modes, floor(freeRAM_GB/8))`), `-NoPerf` (default for `-Modes`), `-Perf` (forces `-Parallel 1`), 1 s polling, exit-aware post-DONE wait, per-mode error checks, and a summary table; updated [docs/final-summary.md](final-summary.md).
4. Verified with `dotnet build Source\OpenWorld.csproj -c Release` and ran `-Modes recycle,seam,player,gen -Parallel 4` (242.2s wall; `seam`, `player`, `gen` passed; `recycle` failed its 351 ms step budget under 4-way contention) and the 12-mode suite at `-Parallel 3` (590.7s wall; 8/12 modes passed 100%, 4 modes hit 351 ms frame-budget contention or pre-existing check failures; evidence in `maintenance/2026-12-11/test-speed/`).

## Results

| Run / Mode | Config | Before (est. seq + perf) | After (wall / mode s) | Passed / Failed / Errors | Clean |
|---|---|---|---|---|---|
| Smoke 4-way (`recycle,seam,player,gen`) | `-Parallel 4 -NoPerf` | ~12–15 min seq | 242.2s wall | `seam` 31/0/0 (241.8s), `player` 137/0/0 (71.7s), `gen` 249/0/0 (84.9s), `recycle` 176/2/0 (79.9s) | False (351 ms budget) |
| Full 12-mode suite | `-Parallel 3 -NoPerf` | ~35 min + up to 60 min `chunks` | **590.7s wall (9m 50s)** | 8/12 clean; 4 had failures | False |
| `chunks` | `-Parallel 3 -NoPerf` | up to 60 min | 464.7s | 563 / 9 / 0 | False |
| `seam` | `-Parallel 3 -NoPerf` | ~5 min | 256.8s | 31 / 0 / 0 | True |
| `fidelity` | `-Parallel 3 -NoPerf` | ~4 min | 168.3s | 406 / 0 / 0 | True |
| `travel` | `-Parallel 3 -NoPerf` | ~4 min | 169.0s | 753 / 6 / 0 | False |
| `windows` | `-Parallel 3 -NoPerf` | ~3.5 min | 145.9s | 98 / 2 / 0 | False |
| `loader` | `-Parallel 3 -NoPerf` | ~4 min | 150.8s | 103 / 3 / 0 | False |
| `catchup` | `-Parallel 3 -NoPerf` | ~2.5 min | 80.1s | 263 / 0 / 0 | True |
| `away` | `-Parallel 3 -NoPerf` | ~2.5 min | 79.5s | 250 / 0 / 0 | True |
| `recycle` | `-Parallel 3 -NoPerf` | ~2 min | 58.4s | 178 / 0 / 0 | True |
| `gen` | `-Parallel 3 -NoPerf` | ~2.5 min | 63.1s | 249 / 0 / 0 | True |
| `player` | `-Parallel 3 -NoPerf` | ~2 min | 48.5s | 134 / 0 / 0 | True |
| `droppods` | `-Parallel 3 -NoPerf` | ~1.5 min | 42.5s | 3 / 0 / 0 | True |
- 2026-12-11 (orchestrator): with the default 550² window, timing budgets reported as INFO under -NoPerf, and the 550² fixture fixes, the full 13-mode suite is clean: 276 s at -Parallel 4, 214 s at -Parallel 7 (`maintenance/2026-12-11/suite550c`, `suite550p7`).
