# Milestone 0 results: the wrap-edge spike

Date: 2026-12-09. RimWorld 1.7.5028 (Waylith), all five DLCs, Harmony. Spike code: `Source/Ring.cs`, `Source/BatchRemoval.cs`, `Source/SelfTest.cs`, `Tools/selftest.ps1`.

## Final status: Milestone 0 passed (2026-12-09)

The first spike (below) was a go for the moving wrap edge and slot recycling, and a no-go for the fixed map seam. Option C fixed the map seam in three stages, each proven by a self-test run in the game:

| Stage | What crosses the map seam | Self-test | Result |
|---|---|---|---|
| 1 | Pathing, regions, rooms, walking pawns | `walk` | 72/0, 0 errors |
| 2 | Drawing: map meshes, things, camera, mouse | `walk` screenshots 04b/04c | visible |
| 3 | Gas, fire, power, linked walls, map mesh updates, temperature, blight | `seam` | 8/0, 0 errors |

Carry forward: the cylinder patches (`Cylinder.cs`, `CylinderRender.cs`, `CylinderNeighbours.cs`) and `BatchRemoval.cs`. `Ring.cs` (the window driver, plain-soil regeneration, the cleared lane) is spike scaffolding: Milestone 1 replaces regeneration with snapshots. Known gaps are listed under [stage 3](#option-c-stage-3-neighbour-systems-across-the-map-seam).

## Verdict (first spike, before option C)

**Go for the moving wrap edge and slot recycling, using plain vanilla systems. No-go for "local cell = global cell mod window size" as written,** because that rule puts a second, fixed seam on the real map edge (local x = W-1 | 0), and vanilla can't make that edge passable.

The design treats the window as having one seam. It has two:

| Seam | Where | What it must do | Result |
|---|---|---|---|
| **Wrap edge** | Between the newest (east) and oldest (west) chunk. It moves one chunk per recycle. | Block everything. | Works with no patches. |
| **Map seam** | The real map edge, x = W-1 next to x = 0. It never moves. | Be invisible: the world is continuous across it. | Fails in every system. |

Under `mod W`, a group walking east always reaches the map seam after at most W cells. The spike crosses it by teleporting each pawn from x = W-1 to x = 0, which is one cell east in global terms (a "hop"). That works for a walking pawn, but breaks pillar 2 ("build without seams") along that line and shows a black void on screen. See [Design changes](#design-changes).

## Go/no-go by system

Evidence comes from the final 750² walk run: `[OWTEST] DONE mode=walk size=750 passed=68 failed=3 errors=0`. The 3 failures are the map-seam checks. Two pawns walked 459 cells east, through 9 slot recycles and 2 map-seam hops.

| System | Wrap edge | After a recycle | Map seam |
|---|---|---|---|
| **Pathing** | PASS: `pathing blocked across=True, open on west side=True, open on east side=True` at start, after each of the 9 recycles, and at the end. | PASS: `new chunk connects to its west neighbour` on every recycle. `pathing after recycle: Ellie walked into a recycled slot at x=255 (global 1005)`. | **FAIL**: `x=748 -> x=1 (5 cells apart globally) reachable=False, path found=False`. A hop (teleport) works: `both pawns teleported from x=W-1 to x=0 and kept their global position`. |
| **Regions** | PASS: `regions differ=True` across the edge every time. | PASS: `every sampled walkable cell has a valid region (1836/1836)` on all 9 recycles. | **FAIL**: `regions at x=749 and x=0 are linked=False`. |
| **Rooms** | PASS: a room built against the edge stops at it (`cells=9, other side is a different room`). Caveat: the edge acts as a wall, so that room reads as enclosed (`enclosed=True touchesMapEdge=False`). It should probably read as outdoors. | PASS: `the wrap-edge room is gone and its cells joined open ground`; `the chunk-border room is gone, no stale Room object`. A 5×5 room across an ordinary chunk border is one enclosed room. | **FAIL**: a walled room spanning x=747..2 becomes two rooms (`same room=False, touchesMapEdge west=True east=True`). |
| **Fog** | PASS: `flood unfog stops at the wrap edge (new side fogged=0, far side fogged=25/25)` on every recycle. | PASS: `slot fully refogged before reveal (37500/37500)`; the new chunk is revealed from its open neighbour. | Not tested as a fog check. Fog is per cell, and with no regions across the seam a flood unfog can't cross it either. |
| **Rendering** | PASS with a caveat: the edge is drawn as a granite wall line, not as an invisible boundary ([02](milestone-0/owtest_02_wrap_edge_start.jpg), [03](milestone-0/owtest_03_after_first_recycle.jpg)). | PASS: recycled chunks draw as fresh soil, with no ghost meshes or leftover things ([03](milestone-0/owtest_03_after_first_recycle.jpg), [06](milestone-0/owtest_06_walking_in_recycled_slot.jpg)). | **FAIL**: the map ends in black at x=749, and the cells at x=0 aren't drawn there ([04](milestone-0/owtest_04_map_seam_approach.jpg), [05](milestone-0/owtest_05_after_hop.jpg)). |
| **Stale state** | n/a | PASS on all 9 recycles: `leftover things=0, despawned in lister=0, bad reservations=0, jobs on destroyed things=0`. | n/a |

Observed side effects of clearing a slot (vanilla reacting to the destruction, not stale state):
- "A roof has collapsed" next to cleared mountains.
- "Mechanoids have woken up" when part of a mech cluster was destroyed.
- A stack of "Area revealed" letters.
- A player-owned animal left behind in a slot is dropped (`dropped 1 player-owned pawn(s)`).

Milestone 1 must turn these off or replace them with snapshots.

Not covered by this spike: save/load of the ring state, and snapshots. Both belong to milestone 1.

## Patches

| Vanilla system | Patch | Why | Fragility |
|---|---|---|---|
| Wrap edge: pathing, regions, rooms, fog | **None.** A column of impassable, fog-blocking walls on the east column of the newest chunk. | Vanilla already handles walls. | Low. It costs one cell column per window, and rooms touching it read as enclosed. |
| `ListerThings.Remove`, `ThingOwner<Thing>.Remove` (for `map.spawnedThings`) | Prefixes that skip per-thing removal for things already taken out in bulk (`BatchRemoval`). | Vanilla finds the thing with `List.IndexOf`, which is O(things on map). Each destroy costs ~1–2 ms, so clearing a slot took 4–180 s. | **High.** My first version deferred the removals, and `Hive.DeSpawn` then counted a half-despawned hive in the lister and threw a NullReferenceException. The fixed version removes everything up front. Any despawn code that iterates the lister mid-batch is a risk, and the code depends on private fields (`listsByDef`, `listsByGroup`, `haulSources`, `stateHashByGroup`). |
| `Storyteller.StorytellerTick` | Skipped during self-tests only. | A raid killed both walkers in one run. | Test-only. |
| Map seam | **Not patched.** | Making x = W-1 adjacent to x = 0 means changing cell adjacency everywhere. That covers the Burst-compiled `PathFinderJob` and its per-cell connectivity grid, `RegionMaker`/links, reachability, `FloodFiller`, `GenAdj`, 720+ `InBounds` call sites, section meshes, pawn tweening and the camera. | Judged too large and too fragile for any milestone. |

## Perf

Each run is a fresh vanilla colony (quicktest, Crashlanded) with the storyteller on (the incident skip came after these runs), idle at Ultrafast (cap 900 TPS) for 30 s. `ms/tick` is the game's own `MeanTickTime`. Memory is the whole game process with all DLCs. "Recycle" is one 50×W slot cleared with batched removal, then revealed, plus regions rebuilt.

| Window | Things | ms/tick | TPS | Private MB | Working set MB | GC heap MB | Map gen | Recycle | Vanilla slot clear (no batching) |
|---|---|---|---|---|---|---|---|---|---|
| 500² | 130k | 0.57 | 898 (capped) | 4,075 | 3,182 | 1,227 | 17 s | 173 ms | 16.3 s / 12.2k things |
| 750² | 147k | 0.51–0.69 | 865–889 (capped) | 5,362–5,643 | 4,264–4,366 | 1,970–2,011 | 19–225 s | 257–415 ms | 9.4–13.1 s / 7–10k things |
| 1000² | 337k | 2.17 | 448 | 8,964 | 7,103 | 3,427 | 169 s | 1.8 s* | 165 s / 18k things |
| 1500² | 581k | 4.66 | 196 | 17,615 | 12,581 | 6,953 | 551 s | 11.2 s* | 296 s / 20k things |

\* Measured with the first, deferred version of `BatchRemoval`. At 1500² most of the cost was outside list removal: 4.1 s to re-fog and unroof, and 4.7 s to destroy 624 buildings. Some other per-cell cost grows with map area.

During the 750² walk, recycles took 309–583 ms each (avg 447 ms, about 25k things per slot on a dense forest map). Mean tick during the walk was 1.7–3.9 ms, including those spikes.

**Recommendation: 750²** (15 slots, render distance under 375 cells).
- It ticks like 500² (~0.6 ms idle).
- It costs ~1.5 GB more than 500² and less than half of 1000²'s memory.
- A recycle is a single ~0.3–0.6 s hitch, once per 50 cells walked.
- 1000² quadruples tick cost and recycle cost. 1500² is impractical: 17.6 GB private memory, 9-minute map gen, 11 s recycles.

Recycles at 750² are still a visible hitch. Spreading one recycle over several frames (despawn in batches, then terrain, then the wrap edge) is the obvious next step.

## Design changes

1. **Glossary: split "wrap edge" into two terms.**
   - *Wrap edge*: the moving boundary between the oldest and newest chunk. It is impassable, and that part of the design holds.
   - *Map seam*: the fixed real map edge where local x wraps. It must be invisible, and vanilla can't do that.
2. **Decide how a window gets past the map seam.** This is the open decision. The options:
   - **a. Hop.** This is what the spike does: teleport the group across the seam. It works and costs nothing. But nothing can be built across one fixed line per window, the void is visible near it, and jobs and paths that cross it are cut short.
   - **b. Re-centre the window.** When the group comes within ~a render distance of the map seam, translate the window's contents by k chunks, which re-indexes everything. That drops "nothing else is re-indexed": there is a hitch every ~W/2 cells walked, and every cached cell in jobs, reservations, lords and designations must be shifted. It could reuse the snapshot save/load from milestone 1, or the window-handover machinery from milestone 3 (a fresh `Map` centred on the group).
   - **c. Patch adjacency so the map is a cylinder in x.** No-go: see the patch table above.

   I'd lean towards **b**, built on milestone 1's snapshot code, and measure the hitch before choosing. **a** is an acceptable stopgap for milestone 1.
3. **Recycling needs a bulk-despawn path** (`BatchRemoval`, or an equivalent) and should be spread over frames. Despawning things one by one with vanilla code costs O(things on map) per thing.
4. **Turn off the vanilla side effects of clearing a slot:** roof collapse, mech-cluster wake, "Area revealed" letters, and player pawns left behind (these should be snapshotted, not dropped).
5. **Make the wrap edge a dedicated invisible, impassable, fog-blocking def** instead of granite walls, and decide whether rooms touching it count as outdoors.

## Reproduce

```powershell
cd Source; dotnet build -c Release      # deploys to <RimWorld>\Mods\OpenWorld
powershell -ExecutionPolicy Bypass -File Tools\selftest.ps1 -Mode walk -Size 750 -OutDir maintenance\<date>\walk
powershell -ExecutionPolicy Bypass -File Tools\selftest.ps1 -Mode seam -OutDir maintenance\<date>\seam
powershell -ExecutionPolicy Bypass -File Tools\selftest.ps1 -Mode perf -Size 1000 -OutDir maintenance\<date>\perf
```

Dev-mode debug actions live under **Open World**: start a ring window (the first 2 colonists), walk the group east 5 chunks, force a slot recycle, and dump chunk ownership.

## Option C, stage 1: the map as a cylinder (pathing, regions, rooms)

Decision (2026-12-09): make the map seam invisible by patching vanilla (option C). Stage 1 is in `Source/Cylinder.cs`. The walk test no longer teleports pawns.

Final 750² walk run: `[OWTEST] DONE mode=walk size=750 passed=71 failed=0 errors=0`.

| Check | Milestone 0 (no patches) | Stage 1 |
|---|---|---|
| Map seam pathing | FAIL: no path | PASS: `x=748 -> x=1 … path nodes=6 (straight line is 6)` |
| Map seam regions | FAIL: not linked | PASS: `regions at x=749 and x=0 are linked=True` |
| Map seam rooms | FAIL: two rooms, both touching the map edge | PASS: `one enclosed room (same room=True, touchesMapEdge west=False east=False)` |
| Walking across the map seam | teleport | PASS: `both pawns walked from x=W-1 to x=0 on an ordinary path (no teleport)` |
| Wrap edge | blocked | PASS: `shortest path from x=248 to x=250 is 749 nodes … regions linked=False` |
| Recycle checks (all 9) | pass | pass; avg 511 ms, max 788 ms |

On a cylinder, the two sides of the wrap edge are still joined the long way round, because the window is one continuous strip of the world. So the wrap-edge check now asserts that nothing steps *through* it: the shortest path goes around the window, and the regions either side are not linked.

What stage 1 patches:

| Vanilla code | Patch | Fragility |
|---|---|---|
| `ConnectivitySource.ComputeAll`, `ComputeCellConnectivity`, `UpdateIncrementally` | Keep the x-edge neighbour bits; compute neighbours with x wrapped; refresh the cells across the seam when an edge cell changes. | Medium: copies vanilla's walkability rule. |
| `PathFinderJob.Execute` | Transpiler: swaps its two `IntVec3 +`/`-` calls for wrapping versions, covering both the neighbour step and the heuristic. It logs an error if it doesn't find exactly 2. This only works because this build runs the "Burst" job as managed code. | Medium-high: breaks if the job's IL changes or real Burst returns. |
| `RegionMaker.CreateLinks`, `TryGenerateRegionFrom` | Add seam links that both sides key identically (root x=0, running north), so `RegionLinkDatabase` shares one link. Only z edges count as map edges. | Medium: relies on the 12-cell region grid making both sides break at the same z. |
| `RegionDirtyer.Notify_WalkabilityChanged`, `DirtyRegionForThing` | Also dirty the regions across the seam. | Low. |
| `PawnTweener.TweenedPosRoot` | A pawn mid-step across the seam is drawn just off the edge, not sliding across the whole map. | Low. |

Spike limit: only one map can be a cylinder at a time (static state).

## Option C, stage 2: drawing across the map seam

The rendering code is in `Source/CylinderRender.cs`. When the camera's view crosses x=W-1 or x=0, the map meshes and dynamic things are drawn a second time (a "ghost pass"). During that pass, vanilla culling runs with the cached view rect shifted by -W, and every mesh queued meanwhile is moved by +W. The camera can leave the map in x, and it wraps back into [0, W) once it is past the edge.

Final 750² walk run: `[OWTEST] DONE mode=walk size=750 passed=72 failed=0 errors=0`.

| Camera at x=749 | Camera past the edge, wrapped to x≈3 |
|---|---|
| ![seam centred](milestone-0/owtest_04b_map_seam_centered.jpg) | ![past the edge](milestone-0/owtest_04c_map_seam_centered_past_edge.jpg) |

In the left image, the cleared lane runs straight across the seam (centre). The terrain edge above and below the lane is real: vanilla generated the two map borders independently. In the right image, the two pawns at x≈742 are drawn on the left, beyond the seam.

What stage 2 patches:

| Code | Patch | Fragility |
|---|---|---|
| `MapDrawer.DrawMapMesh`, `DynamicDrawManager.DrawDynamicThings` | Postfix: run again with `CameraDriver.lastViewRect` (static cache) shifted, for a ghost pass. | Medium: relies on the view-rect cache. |
| Waylith `MeshDrawSubmission.Enqueue` / `EnqueueInstanced` | During a ghost pass, add the offset to the matrix translation (`M14`). | Medium-high: Waylith engine internals. |
| `CameraDriver.Update` | Transpiler: the x clamp wraps instead of clamping. | Medium. |
| `MapEdgeClipDrawer.DrawClippers` | Draw only the north/south clippers. Vanilla's east/west ones are opaque quads above everything, and they hid the ghost strip on the first two attempts. | Low. |
| `UI.MouseCell` | Clicks on the ghost strip hit the real, wrapped cell. | Low. |

Known gaps:
- Name labels and other on-screen interface overlays aren't drawn on the ghost copy. The pawns in the right image have no labels.
- The `map seam rendering` self-test check only counts queued ghost meshes. It passed while the clippers still covered the strip, so the screenshots are the real evidence.
- There is no FPS measurement yet for the ghost pass. It only runs while the view crosses the seam, and there it roughly doubles the section draws in view.

## Option C, stage 3: neighbour systems across the map seam

`Source/CylinderNeighbours.cs`. Most neighbour code computes `cell + direction` and then drops the result with `InBounds`. In the listed methods, that arithmetic now wraps x, so the cell across the seam is found instead.

The `seam` self-test builds each case in its own row band at x = W-1 | 0. Every check **failed on the stage 2 build** (`passed=1 failed=7`; the one pass is "no errors") and passes with stage 3:

```
PASS: gas: toxic gas released at x=749 spreads across the seam (density x=0: 12, x=748: 11)
PASS: fire: a fire at x=749 spreads across the seam (fires at x=0..2: 3)
PASS: power: conduits either side of the seam share one power net (same net=True)
PASS: linked walls: a wall at x=0 links west to a wall at x=749 (True) but not to an empty cell (False)
PASS: map mesh: a building change at x=0 dirties the section at x=749
PASS: temperature: heat pushed into the seam wall at x=0 warms the room at x=747..749 (enclosed=True, 20 -> 75.6 C)
PASS: blight: blight at x=749 spreads to the crop at x=0 (blightable=True, blighted=True)
DONE mode=seam size=750 passed=8 failed=0 errors=0
```

The temperature check's room setup was fixed after the baseline run (it had a wall at x=W-1), so its baseline failure is by reasoning: unpatched, `PushHeat` never looks past x=0. The `walk` test still passes 72/0 with stage 3 in place.

![seam systems](milestone-0/owtest_seam_systems.jpg)

The room at the top spans the seam, and its walls join into one closed box. Below it are the linked wall pair, the lone wall, the conduit run, the burnt grass and the gas tint.

| Vanilla code | Patch | Fragility |
|---|---|---|
| `GasGrid.TryDiffuseGases`, `Fire.TrySpread`, `MapDrawer.MapMeshDirty`, `RoomTempTracker.RegenerateEqualizeCells` / `EqualizeTemperature`, `GenTemperature.PushHeat(IntVec3…)` / `EqualizeTemperaturesThroughBuilding` | Transpiler: `IntVec3 +`/`-` become wrapping versions. It logs an error if a method has none. | Medium: per-method list. |
| `GenAdj.CellsAdjacentCardinal(Thing)` | Wrap the cells (power nets). | Low. |
| `Graphic_Linked` / `Graphic_LinkedAsymmetric.ShouldLinkWith` | Wrap the cell, so the seam is no longer a map edge for linking. | Low. |
| `GenRadial.ProcessEquidistantCells` | On the cylinder, wrap cells instead of dropping them (blight). | Low: a reimplementation of ~20 lines. |

Known gaps, carried into Milestone 1:
- **Not exhaustive.** 444 files call `InBounds`. Stage 3 covers the named systems only. Not audited: power *connectors* (a building finding a conduit across the seam), `GenAdjFast` users (e.g. `TryGetAirTemperatureAroundThing`), flood fills (gas overflow, fog), explosions/radius effects, sparks flying the long way, AI cell searches. Fix each as a feature hits it; the transpiler list makes that a one-line addition.
- **One map.** Wrapping uses a global width, so with a cylinder enabled, the stage 1 and stage 3 arithmetic would also wrap on any other map wider than it. That needs per-map state before a second map (caravans, quest sites) coexists.
- From stage 2: no labels on the ghost strip, and no FPS number for the ghost pass.
