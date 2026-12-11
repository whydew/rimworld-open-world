# Milestone 11: vanilla parity — task log

Branch `t3/milestone-11`, stacked on `t3/milestone-10` (PR #13). Design: [open-world-design.md](open-world-design.md) item 11. Running unattended; open decisions go to [assumptions-to-review.md](assumptions-to-review.md).

## Progress

- 2026-12-11: Read M10 numbers. Biggest gaps: managed heap not freed after windows go (`travel` gcMB 3945 and `windows` 3110 with one map, vs 2408 vanilla), private memory (up to 2.2×), save size (148–304 MB vs 113) and ms/tick (1.3–1.8 vs 1.19 today). Added probe hook lines (`perf ultrafast start`, `perf memory`) and `maintenance/2026-12-11/profile-watch.sh` (dotnet-trace + dotnet-gcdump attach).
