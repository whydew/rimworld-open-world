# Odyssey gravships in the open world

Workshop comments, 2026-12-17: (1) the Odyssey "The Gravship" start puts the crew on the planet, not the orbital relay; (2) a gravship that lands on another tile gets a vanilla map ("the continuous terrain is disabled"); (3) a question about World Domination 2.

## Log

- 2026-12-17: Cause (1). `Patch_OpenWorldStart` forced `OpenWorld_Start` on every new game. `ScenPart_ForcedMap` had set the orbit start tile and the `OrbitalRelay` generator. Fix: the override applies only when the start tile is on the surface layer (`Source/Window.cs`).
- 2026-12-17: Cause (2). `GravshipUtility.ArriveNewMap` builds a vanilla map for the target tile. Takeoff calls `AbandonMap`, which deletes the departure map without storing its chunks. Fix in `Source/GravshipLanding.cs`. A surface landing builds or reuses the window holding the tile (`Windows.PrepareLanding`, which reuses the fast-travel arrival steps), reveals the landing area and runs vanilla's landing-marker flow. `AbandonMap` is skipped for windows, so an emptied window stores its chunks and closes as usual. Window management pauses during a takeoff or landing (`GravshipLanding.InProgress`).
- 2026-12-17: (3) World Domination 2 (3680501610) is removed from Steam, so it can't be tested. Reply only, no code change.
- 2026-12-17: New self-test mode `gravship`: starts the Gravship scenario, then flies orbit → surface and window → surface through the real takeoff and landing cutscenes.
- 2026-12-17: `gravship` self-test: 24 passed, 0 failed (`maintenance/2026-12-17/steam-comments/gravship4`; final code: 26 passed). Regressions droppods, travel, windows, gen: 428 passed, 0 errors (`regress1`). One red error is logged while vanilla generates the orbital relay, before any window exists: `GenStep_Scatterer.TryFindScatterCell` NRE. A scenario scatterer finds no cell, and vanilla's warning text reads its null `def`. All Open World map-gen patches are no-ops outside chunk generation, so this is inferred to be vanilla. It is not proven: the Baseline harness doesn't build on `main` (`PerfProbe.cs` refers to `ExpeditionMetrics`).
