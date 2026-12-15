# Landmark start fixes

Pre-existing issues found during the Biomes! Caverns work (`docs/biomes-caverns-log.md` on PR #50).

## Repro

`-openWorldStartLandmark=<LandmarkDef>` (through `OW_EXTRA_ARGS`) starts the quick test on the lowest-numbered settleable tile with that landmark, so the start window builds it.

`$env:OW_EXTRA_ARGS='-openWorldStartLandmark=Ruins'; Tools\selftest.ps1 -Mode gen -NoPerf` starts on Tasdor Ruins (tile 4678, seed `openworld`).

## Log

- 2026-12-14: Repro on `main` (f930fd7) with the option: 3 red errors, `Tried to get a resource "Things/Gas/..." from a different thread`, from `SectionLayer_Gas..ctor` (`maintenance/2026-12-14/start-features/repro-landmark`).
- Cause: `Landmarks.Build` makes a scratch map with `WindowCreation.Steps`, which built every section. The start window runs on the map-generation thread, and the first `SectionLayer_Gas` loads the gas textures there. Vanilla sets `gasMatSet` before the load fails, so gas stays untextured all session.
- Fix: a scratch map is never drawn, so `WindowCreation.Steps` no longer builds its sections; `MapDrawer.Dispose` skips a drawer that never built any. New `gen` check: the gas material has its textures.
- Landmark start after the fix: 149 passed, 0 errors (`fix1-landmark`). Regression `fidelity`, `site`, `gen`, `loader`: 137/21/148/84 passed, 0 failed, 0 errors (`fix1-regress`).
