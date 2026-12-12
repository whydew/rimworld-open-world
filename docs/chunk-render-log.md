# Rendering recycled chunks

A fresh strip of 11 chunks took **532 ms** median from request to clean meshes, down from **900 ms** on PR #25 (`57b8b38`). That is 1.69× faster. A 100× reduction would require 9.00 ms. The wait *after* loading fell by more than 100× because rendering now overlaps loading. The CPU cost of rebuilding meshes remains significant.

## Walking

The `stream` test orders the colonists eight chunks east at ultrafast speed. It measures the first six strips against the original trigger, when the group's center is two chunks east of the previous window center. This is independent of when the new code requests a recycle. Each strip must contain 27,500 newly generated cells and have no leftovers. The timer observes the first frame with every overlapping section clean.

| One walk per build, 550 cells | PR #25 | Optimized |
| --- | ---: | ---: |
| Strips first ready before crossing | 0/6 | 6/6 |
| Time relative to crossing | 1,435–7,216 ms late | 371–1,076 ms early |
| Longest continuous simulation suspension | 458 ms | 332 ms |
| Worst observed frame during the walk | 123 ms | 98 ms |

A clean mesh can become dirty again when simulation continues or another strip loads. At the six crossing frames the optimized test saw 1, 28, 30, 0, 0 and 0 dirty sections respectively. The first clean frame measures initial rendering. It does not guarantee that subsequent redraws are finished or that movement is hitch-free. The route runs on live pawns, whose speed, path and stops vary across starts. The frozen JPEG matched the old readback byte for byte on the first capture.

## Forced requests

Run `Tools/selftest.ps1 -Mode recycle -Size 550 -NoPerf` after building the mod. The test pauses simulation and forces three moves east, three west, three north and three south. Each east or north move generates 27,500 cells. West and south restore snapshots. These requests bypass prediction. For the walking test, use `-Mode stream`.

Both builds ran the same instrumented forced test twice in RimWorld 1.7.5005, seed `openworld`, TemperateForest. Runs were serial and included the cold first move. The baseline failed only the new early-readiness check both times. Each optimized run passed 165 checks with zero errors.

| Fresh ground, 12 moves per build | PR #25 | Optimized |
| --- | ---: | ---: |
| Median request to clean meshes | 900.4 ms | 531.6 ms |
| Median additional wait after loading | 144.7 ms | 0 extra frames |
| Sum of additional waits | 3,954.7 ms | 10.1 ms |
| Moves needing no extra redraw frame | 0/12 | 11/12 |
| Sections ready in the load completion frame | 0/1,452 | 1,447/1,452 |
| Frames over 33.4 ms | 81 | 16 |
| Worst frame | 117.2 ms | 89.5 ms |

Snapshot returns took 668.1 ms median before and 406.3 ms after. The test checks pending flags and deferred layers on every section overlapping the incoming slots. This measures CPU mesh readiness, not display presentation. The harness records `wallMs` and `loadedMs` in `perf recycleFrames`. Subtract per move to calculate the additional wait. A zero means no additional frame was needed. Same-frame work still counts toward the total time. The 392× reduction in summed wait includes cold starts and is sensitive to frame boundaries.

## Measured limits

Each `perf meshReplay` rebuilds the just-finished strip on the paused map. It reapplies terrain, fog and thing flags to each of the 99–132 sections. It times only the overlapping `Section.TryUpdate` calls, excluding frame waits, then times the same calls again with clean flags.

Across the four runs, the fastest dirty replay took 40.11 ms. Clean controls took 0.003–0.017 ms per strip. Median dirty replay time was 54.9 ms before and 63.4 ms after. Generation alone took at least 56.0 ms in the optimized build. These are observed costs for this scene and engine path. They do not establish a universal minimum. A forced 9 ms response would require avoiding or preparing much of this work before an unpredictable request.

## Implementation

- For a single moving window, start early when the group midpoint has moved 30 cells off center, all anchors are walking outward and their destination midpoint is at least a chunk ahead of the window center. The ten-cell gap between opposite triggers prevents oscillation at a border. Stationary anchors and multiple windows retain the original trigger.
- Capture frozen images while the map can still tick. Copy RGBA rows in bulk and recheck changed sections and player positions before unloading. Simulation snapshots still run under suspension. Consecutive owned slots share one unload and region rebuild. Foreign slots and transfers to another window still take separate paths.
- Warm finished slots under the mesh budget, leaving shared sections for the next slot. Use spare time in the completion frame and prioritize remaining sections during background updates. Keep PR #25's perimeter invalidation. Offscreen updates retain each layer's dirty bit, so the overlapping update can finish just the affected layers.

## Evidence

Local logs are under `maintenance/2026-12-11/chunk-render/`. Compare `before` and `before2` against `finish` and `verify2` with `stats.py`. The walking runs are `move-pr25` and `verify2`. An earlier concurrent `chunks` run failed one straggler assertion after two walkers stalled 35–37 cells short. A solo run with temporary position tracing passed 524 checks. The cause of the initial failure is unresolved. The trace was removed and the assertion remains unchanged.

Final acceptance on the shipped build (`acceptance2`, serial runs): `chunks` 502/502 (straggler check and save/load hashes included), `seam` 31/31, `windows` 105/105, all with zero errors.
