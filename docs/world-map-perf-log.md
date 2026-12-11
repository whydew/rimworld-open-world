# World map, minimap, fast travel, test speed and FPS (2026-12-11)

User asks (from the request images): (1) testing 100× faster, (2) FPS 100× better, (3) fast travel from the world map instead of the pawn gizmo, (4) world map shows the base (size, wealth, pawns, weather) and individual pawns or groups, and clicking jumps to them, (5) an in-map minimap with pawn locations.

Branch `t3/world-map-pawns-testing-perf`, based on PR #17 (`d491130`, still open) because #17 changes the same recycle/FPS code.

- Baseline numbers: the full suite takes ~35 min plus up to 60 min for `chunks` (m11-suite2 logs); each mode spends ~45 s in the end perf probe. The end probe at 1× gives fps 59 vs vanilla 230 on the same 750² map.
- Split: Gemini (`gemini-4-hydrogen`) builds the parallel test harness; Sol (`gpt-6.2-sol`, medium) builds the world map, fast travel and minimap UI; the orchestrator profiles and fixes FPS. Game access is serialized by the lock directory `C:\Users\15bla\.t3\rimworld-open-world-game.lock`.
