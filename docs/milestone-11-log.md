# Milestone 11: vanilla parity — task log

Branch `t3/milestone-11`, stacked on `t3/milestone-10` (PR #13). Design: [open-world-design.md](open-world-design.md) item 11. Running unattended; open decisions go to [assumptions-to-review.md](assumptions-to-review.md).

## Progress

- 2026-12-11: Read M10 numbers. Biggest gaps: managed heap not freed after windows go (`travel` gcMB 3945 and `windows` 3110 with one map, vs 2408 vanilla), private memory (up to 2.2×), save size (148–304 MB vs 113) and ms/tick (1.3–1.8 vs 1.19 today). Added probe hook lines (`perf ultrafast start`, `perf memory`) and `maintenance/2026-12-11/profile-watch.sh` (dotnet-trace + dotnet-gcdump attach).
- 2026-12-11: Profiled `travel`, `baseline`, `recycle` (dotnet-trace sampled at the Ultrafast probe; `m11/prof-*`). Open World's own code is <1% of tick time; ticks are vanilla work on more content. Heap dump: 5 `Map` objects with 1 live; vanilla `WorkGiver_TakeToPen` caches (`Dictionary<Map,…>` + a pawn) keep removed maps alive. Fix: `Source/MapRelease.cs` (4a9db88). Save census (`m11/census-*.txt`): our generator makes 44% more plants and ~2× the wild animals of vanilla on the same tile.
- 2026-12-11: Delegated to Codex `gpt-6.1-sol` (medium): brief B save size (snapshot things deflated, vanilla rock compression on window maps; `m11/brief-B-save-size.md`), brief C content density to vanilla's (`m11/brief-C-content-density.md`, own worktree).
- 2026-12-11: Merged B (`bcc8c3f`: snapshot things/designations deflated in the save, vanilla rock compression back on window maps; hashes skip IDs of things vanilla compresses) and C (`4dad23f`: unbiased animal groups, vanilla plant target/growth/age) plus a measured plant saturation factor 0.763 (`a84281f`). First travel run: 756/0, save 296 → 114 MB, things 341k → 258k.
- 2026-12-11: gcdump is lossy on this runtime, so added `Source/LeakScan.cs` (`OW_EXTRA_ARGS=-openWorldLeakScan`): BFS from every static field to each removed map still alive. Retainers found: `Windows.LastBuilt` and vanilla `StudyManager.studiableThingsCache`; both cleared on map removal now (`Source/MapRelease.cs`), plus a sweep of static `Dictionary<Map,…>` caches.
