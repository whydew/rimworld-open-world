# Milestone 11: vanilla parity — task log

Branch `t3/milestone-11`, stacked on `t3/milestone-10` (PR #13). Design: [open-world-design.md](open-world-design.md) item 11. Running unattended; open decisions go to [assumptions-to-review.md](assumptions-to-review.md).

## Progress

- 2026-12-11: Read M10 numbers. Biggest gaps: managed heap not freed after windows go (`travel` gcMB 3945 and `windows` 3110 with one map, vs 2408 vanilla), private memory (up to 2.2×), save size (148–304 MB vs 113) and ms/tick (1.3–1.8 vs 1.19 today). Added probe hook lines (`perf ultrafast start`, `perf memory`) and `maintenance/2026-12-11/profile-watch.sh` (dotnet-trace + dotnet-gcdump attach).
- 2026-12-11: Profiled `travel`, `baseline`, `recycle` (dotnet-trace sampled at the Ultrafast probe; `m11/prof-*`). Open World's own code is <1% of tick time; ticks are vanilla work on more content. Heap dump: 5 `Map` objects with 1 live; vanilla `WorkGiver_TakeToPen` caches (`Dictionary<Map,…>` + a pawn) keep removed maps alive. Fix: `Source/MapRelease.cs` (4a9db88). Save census (`m11/census-*.txt`): our generator makes 44% more plants and ~2× the wild animals of vanilla on the same tile.
- 2026-12-11: Delegated to Codex `gpt-6.1-sol` (medium): brief B save size (snapshot things deflated, vanilla rock compression on window maps; `m11/brief-B-save-size.md`), brief C content density to vanilla's (`m11/brief-C-content-density.md`, own worktree).
