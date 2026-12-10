# RimWorld 1.7 Snapshot Serialization & Despawn Research

Source of truth: `Assembly-CSharp.dll` (RimWorld 1.7.5005, Waylith/.NET 10) inspected with `ilspycmd`.

---

## 1. How Map Grids Are Saved (`MapFileCompressor`, Utilities, 1.7 Grid Layers)

- **Compression & Base64 helpers:**
  - `Verse.DataSerializeUtility`: packs `byte[]`/`ushort[]`/`int[]`/`uint[]` little-endian (`SerializeByte`, `SerializeUshort`, `SerializeInt`, `SerializeUint` and `Load*`).
  - `Verse.MapSerializeUtility`: adapts `Map.info.NumCells` + `map.cellIndices.IndexToCell(idx)` to `DataSerializeUtility`.
  - `Verse.MapExposeUtility`: wraps `MapSerializeUtility` + `DataExposeUtility.LookByteArray`.
  - `Verse.DataExposeUtility.LookByteArray(ref byte[] arr, string label)`: deflate-compresses `arr` (`CompressUtility.Compress`), base64-encodes with 100-char line breaks, and writes `<label>Deflate>` (or raw `<label>` if deflate didn't shrink). `LookBoolArray` / `LookBitArray` bit-pack 8 bools/byte then call `LookByteArray`.
- **`Verse.MapFileCompressor`:**
  - Used only for `thing.IsSaveCompressible()` things (e.g., natural stone walls/plants without comps or references, verified via `CompressibilityDecider.DetermineReferences()`). Stores `ushort` `def.shortHash` per cell via `MapSerializeUtility.SerializeUshort`.
  - **Warning:** `shortHash` is per-DefDatabase-session (`Def` hashes can shift if a mod list changes), and `MapFileCompressor` drops all instance fields (HP, growth, age, rotation, custom comps).
- **Per-cell grid `ExposeData()` in 1.7:**
  - `Verse.TerrainGrid`: saves **five** grids via `MapExposeUtility.ExposeUshort` (`def?.shortHash ?? 0`, using `BackCompatibility` / `DefDatabase<TerrainDef>.GetByShortHash`):
    1. `topGrid` (`TerrainDef[]`, default `TerrainDefOf.Soil`)
    2. `underGrid` (`TerrainDef[]`, default `null` — underlying natural terrain beneath `layerable` floors)
    3. `foundationGrid` (`TerrainDef[]`, default `null` — 1.7 foundation layer, e.g. bridges/substructure; `TerrainAt(ind)` returns `tempGrid ?? (underGrid == null && foundationGrid != null ? foundationGrid : topGrid)`)
    4. `tempGrid` (`TerrainDef[]`, default `null` — temporary terrain e.g. ice)
    5. `colorGrid` (`ColorDef[]`, painted floor colors via `shortHash`)
    - Also `RimWorld.TempTerrainManager` (`map.tempTerrain`): saves `freezeManager` and `terrainToRemove` (`PriorityQueue<TerrainRemoveTick, int>`) for timed temporary terrain removal.
  - `Verse.RoofGrid`: `MapExposeUtility.ExposeUshort` (`roofDef?.shortHash ?? 0`, label `"roofs"`).
  - `Verse.SnowGrid`: `NativeArray<float> depthGrid` (`[0, 1]`) quantized to `ushort` (`Mathf.RoundToInt(depth * 65535f)`) via `MapExposeUtility.ExposeUshort`.
  - `Verse.FogGrid`: `NativeBitArray fogGrid` saved via `DataExposeUtility.LookBitArray(..., map.Area, "fogGrid")`.
  - *(Note: `Map.ExposeComponents` also saves `sandGrid`, `substructureGrid`, `pollutionGrid`, `gasGrid` if active/relevant.)*
- **Serializing one 50×50 sub-rect (2,500 cells):**
  - Loop `lz = 0..49`, `lx = 0..49` (`idx = lz * 50 + lx`) reading from `(slotOriginX + lx, 0, slotOriginZ + lz)`.
  - Use `DataSerializeUtility.SerializeUshort(2500, ...)` + `DataExposeUtility.LookByteArray` for `topGrid`, `underGrid`, `foundationGrid`, `tempGrid`, `colorGrid`, `roofGrid`, `snowGrid` (using `TerrainDef.defName` palette table OR `shortHash` + string palette if mod-safety matters), and `DataExposeUtility.LookBoolArray(ref fogBits, 2500, "fog")` for fog.

**Recommendation:** Serialize each 50×50 grid using `DataSerializeUtility` + `DataExposeUtility.LookByteArray` / `LookBoolArray` (5 KB uncompressed per ushort grid, much smaller deflated), capturing all five `TerrainGrid` layers (`top`, `under`, `foundation`, `temp`, `color`), `RoofGrid`, `SnowGrid`, and `FogGrid`. Do NOT use `MapFileCompressor` for snapshots — deep-save all chunk `Thing`s instead so rock HP, plant growth/age, and comps survive intact (or only compress natural rock/wild plants if profiling proves `Scribe_Deep` too slow, accepting loss of HP/growth).

---

## 2. Scribing Unspawned Things & Cross-Reference Resolution

- **How `Scribe_Deep`, `Scribe_References`, `CrossRefHandler`, and `LoadedObjectDirectory` work:**
  - `Verse.Game.ExposeSmallComponents()` runs inside `Game.LoadGame()` **before** `world` and **before** `maps`, and calls `Scribe_Collections.Look(ref components, "components", LookMode.Deep, this)`.
  - Every `IExposable` loaded via `Scribe_Deep` (`Verse.ScribeExtractor.SaveableFromNode<T>`) is registered into `Scribe.loader.crossRefs.RegisterForCrossRefResolve(exposable)` and `Scribe.loader.initer.RegisterForPostLoadInit(exposable)` (unless value type or `Name`).
  - After all nodes (`components`, `world`, `maps`) finish `LoadSaveMode.LoadingVars`, `Verse.ScribeLoader.FinalizeLoading()` calls `crossRefs.ResolveAllCrossReferences()`:
    1. Switches to `LoadSaveMode.ResolvingCrossRefs`.
    2. Registers every `ILoadReferenceable` (every `Thing`, `Pawn`, `Job`, `Zone`, etc.) into `Verse.LoadedObjectDirectory` by `GetUniqueLoadID()` (`"Thing_" + ThingID`) and `thingIDNumber`.
    3. Re-runs `ExposeData()` on every registered `IExposable` so `Scribe_References` and `Scribe_TargetInfo` resolve via `TakeResolvedRef<T>()`.
    4. Runs `initer.DoAllPostLoadInits()` (`LoadSaveMode.PostLoadInit`).
  - On save, `Verse.DebugLoadIDsSavingErrorsChecker` verifies that every `Scribe_References` target was also `Scribe_Deep`-saved **once** (warns if missing or deep-saved twice).
- **`Thing` / `ThingOwner` when unspawned:**
  - `Thing.ExposeData()` saves `def`, `id` (`ThingID`), `map` (`mapIndexOrState`), `pos` (`positionInt`), `rot` (`rotationInt`), `health`, `stackCount`, `stuff`, `faction` (`GetUniqueLoadID()`). On load, if `mapIndexOrState >= 0` in XML, it resets `mapIndexOrState = -1` (ready for `GenSpawn.Spawn`).
  - `Verse.ThingOwner<T>` saves `innerList` with `contentsLookMode` (default `LookMode.Deep`) and re-links `holdingOwner = this`. However, `ThingOwner.TryAdd` with `canMergeWithExistingStacks: true` merges identical stacks and `GenSpawn.Spawn` removes from `holdingOwner` anyway. A plain `List<Thing>` with `Scribe_Collections.Look(ref things, "things", LookMode.Deep)` matches `Map.loadedFullThings` (`Map.ExposeData`) and avoids unintended stack merging or `IThingHolder` boilerplate.
- **What breaks if a spawned thing/pawn references a despawned one (or vice versa):**
  1. **Save/Load resolution:** Because `GameComponent` objects are deep-saved, `LoadedObjectDirectory` DOES contain all snapshotted `Thing`s/`Pawn`s, so `Scribe_References` (e.g., `Pawn_RelationsTracker.directRelations`, `PlayLog`, `Tale`, `Quest`) resolves cleanly without errors!
  2. **Bed ownership (`Building_Bed` / `CompAssignableToPawn_Bed`):** `Building_Bed.DeSpawn(DestroyMode.Vanish)` triggers `CompAssignableToPawn.PostDeSpawn`, which calls `TryUnassignPawn(pawn, sort: false, uninstall: true)` → `pawn.ownership.UnclaimBed()` and moves `pawn` into `bed.uninstalledAssignedPawns`, **AND** `Building_Bed.DeSpawn` resets `ForOwnerType = Colonist`, `Medical = false`, `alreadySetDefaultMed = false`, and posts `MessageBedLostAssignment`! On re-spawn, `CompAssignableToPawn.PostSpawnSetup` re-assigns `uninstalledAssignedPawns` only if `CanSetUninstallAssignedPawn` is true (colonist/prisoner hasn't claimed another bed).
  3. **Active pawn jobs & reservations:** `Thing.DeSpawn` releases `map.physicalInteractionReservationManager.ReleaseAllForTarget(this)` **but does NOT release `map.reservationManager` (`ReservationManager.ReleaseAllForTarget` is only in `Thing.RemoveAllReservationsAndDesignationsOnThis`, called by `Thing.Destroy`)!** If a spawned colonist had a job targeting a thing in an unloaded chunk, `curJob` fails/aborts on next tick (if driver checks `FailOnDespawnedOrNull`), or holds a stale reservation in `ReservationManager` until job end.

**Recommendation:** Deep-save snapshot things in a `List<Thing>` (`LookMode.Deep`) inside the `GameComponent`. Before despawning chunk things on unload, call `map.reservationManager.ReleaseAllForTarget(thing)` and `map.attackTargetReservationManager.ReleaseAllForTarget(thing)` (if `IAttackTarget`) so active colonists never keep stale reservations on despawned targets. Save/restore `Building_Bed` state (`ForOwnerType`, `Medical`, `OwnersForReading`) or re-apply bed metadata explicitly around `DeSpawn`/`Spawn`.

---

## 3. Pawns Kept Outside Any Map (`WorldPawns` vs. Deep-Scribed List)

- **`RimWorld.Planet.WorldPawns` & `WorldPawnGC`:**
  - `WorldPawns.PassToWorld(pawn, discardMode)` requires `!pawn.Spawned`, calls `PawnComponentsUtility.RemoveComponentsOnDespawned(pawn)`, and puts living pawns in `pawnsAlive` (`AddPawn`).
  - **Side effects of `WorldPawns`:**
    1. `AddPawn` immediately auto-tends injuries (`ShouldAutoTendTo` + `TendUtility.DoTend`), sets `becameWorldPawnTickAbs`, and `WorldPawnsTick()` actively **ticks** `pawnsAlive` (`DoTick()`) and mothballs (`TickMothballed(15000)`) — breaking Milestone 1's frozen-chunk invariant.
    2. Every 15,000 ticks, `WorldPawnGC.PawnGCPass()` checks `GetCriticalPawnReason(pawn)` (`Colonist`, `BondedAnimal`, `FactionLeader`, `Kidnapped`, `CaravanMember`, `ForceKept`, `InPlayLog`/`InBattleLog`/`InActiveTale`, `ReservedByQuest`, etc.). Wild animals have **no** critical reason unless `KeepForever` (`pawnsForcefullyKeptAsWorldPawns`) is used — otherwise `WorldPawnGC` marks `markedForDiscard = true` and calls `RemoveAndDiscardPawnViaGC` (`Destroy()` + `Discard()`).
  - **Duplication risk:** `WorldPawns.ExposeData` deep-saves `pawnsAlive`, `pawnsMothballed`, and `pawnsDead`. If a pawn is BOTH in `WorldPawns` and in a `GameComponent` `LookMode.Deep` list, `DebugLoadIDsSavingErrorsChecker` flags duplicate deep-saves and `LoadedObjectDirectory.RegisterLoaded` fails with duplicate `ThingID` on load.
- **Unspawned `Pawn.ExposeData()` and relations:**
  - `Pawn.ExposeData()` cleanly serializes unspawned pawns (`mapIndexOrState = -1`, `mindState`, `jobs`, `stances`, `health`, `ageTracker`, `needs`, `relations`, `equipment`, `apparel`, `inventory`, `ownership`, `roping`, `playerSettings`, `training`, etc.). `Pawn.DeSpawn` already calls `PawnComponentsUtility.RemoveComponentsOnDespawned(this)` (which nulls transient `pather`, `rotationTracker`, `natives`, `filth`, `roping`, `flight`, `caller`, `interactions`, `drafter`), and `Pawn.SpawnSetup` recreates them via `AddComponentsForSpawn(this)`.
  - `Pawn_RelationsTracker.ExposeData()` saves `directRelations` (`Scribe_References` to `otherPawn`) and removes `null` entries in `PostLoadInit`. Because our `GameComponent` registers all snapshotted pawns in `LoadedObjectDirectory`, cross-references to/from active-map or `WorldPawns` pawns resolve cleanly. (`PawnsFinder.AllMapsWorldAndTemporary_Alive` does NOT include our `GameComponent` list, preventing unexpected vanilla mutation.)

**Recommendation:** Store frozen snapshotted non-player pawns (wild animals, raiders, traders, tame animals if any leave) in our `GameComponent`'s own deep-scribed `List<Thing>` (`LookMode.Deep`) — **never** pass them to `Find.WorldPawns.PassToWorld`. Verify `!Find.WorldPawns.Contains(pawn)` before storing so zero duplication or `WorldPawnGC` discard can occur.

---

## 4. Despawn Without Destroy & Re-Spawning Faithfully

### What `DeSpawn(DestroyMode.Vanish)` Cleans Up vs. Side Effects to Guard
- **`Verse.Thing.DeSpawn(DestroyMode.Vanish)`:** Deregisters from regions, `spawnedThings`, `listerThings`, `thingGrid`, `coverGrid`, `SignalManager`, `tooltipGiverList`, `linkGrid`, `Selector`, `dynamicDrawManager`, `regionDirtyer`, `pathing`, `reachability`, `TickManager`, `listerHaulables`, `listerMergeables`, `attackTargetsCache`, `physicalInteractionReservationManager`, `enrouteManager`, `haulDestinationManager`, `SlotGroup.Notify_LostThing`, sets `mapIndexOrState = -1` and `despawnedTick`. Does **not** touch `stackCount`, `HitPoints`, or `map.reservationManager`.
- **`Verse.ThingWithComps.DeSpawn` → `CompPower.PostDeSpawn`:**
  - On `DestroyMode.Vanish`, cleanly detaches `connectChildren` and calls `map.powerNetManager.Notify_TransmitterDespawned(this)` / `Notify_ConnectorDespawned(this)`. (Power nets automatically rebuild when re-spawned via `CompPower.PostSpawnSetup`.)
  - **Trap:** `DestroyMode.WillReplace` skips `powerNetManager` removal — do **not** use `WillReplace` for chunk unload.
- **`Verse.Building.DeSpawn(DestroyMode.Vanish)` side effects:**
  1. **Attached buildings:** Iterates `GenConstruct.GetAttachedBuildings(this)` and calls `MakeMinified()` or `Destroy(mode)` on them! **Fix:** Despawn attached buildings (`def.building.isAttachment`) **before** walls/support edifices, or snapshot all buildings in a pass where attachments are removed first.
  2. **Fog:** If `def.MakeFog`, calls `map.fogGrid.Notify_FogBlockerRemoved(this)` → can call `FloodUnfogAdjacent` and fire "Area revealed" letters! **Fix:** Suppress `Notify_FogBlockerRemoved` during chunk unload.
  3. **Roofs:** If `def.holdsRoof`, calls `RoofCollapseCellsFinder.Notify_RoofHolderDespawned(this, map)` → marks nearby roofs in `map.roofCollapseBuffer`! **Fix:** Clear roofs in the unloaded slot first (after snapshotting `RoofGrid`) and/or suppress `Notify_RoofHolderDespawned` (or protect the adjacent loaded chunk border from collapsing).
  4. **Smoothable designations:** Calls `SmoothSurfaceDesignatorUtility.Notify_BuildingDespawned` (`DesignationDefOf.SmoothWall`) and `map.designationManager.Notify_BuildingDespawned` (deletes designations with `DesignationDef.removeIfBuildingDespawned`). **Fix:** Snapshot designations **before** despawning buildings.
  5. **Beds:** `Building_Bed.DeSpawn(Vanish)` resets `ForOwnerType`, `Medical`, `alreadySetDefaultMed`, unassigns owners (`CompAssignableToPawn_Bed`), and posts `MessageBedLostAssignment`.
- **`RimWorld.Plant.DeSpawn`:** Notifies `Blight?.Notify_PlantDeSpawned()`. Keeps `Growth`, `Age`, `sown`, `unlitTicks`.
- **`RimWorld.Filth.DeSpawn`:** Calls `map.listerFilthInHomeArea.Notify_FilthDespawned(this)`. Keeps `thickness`, `growTick`, `disappearAfterTicks`, `sources`, `drawInstances`.
- **`Verse.Pawn.DeSpawn`:** Stops jobs (`jobs.StopAll()`), stops `pather`, `roping?.Notify_DeSpawned()`, `ClearAllReservations(false)`, `map.mapPawns.DeRegisterPawn(this)`, `PawnComponentsUtility.RemoveComponentsOnDespawned(this)`. Keeps `HitPoints`, health, inventory, equipment, apparel, relations.

### What `GenSpawn.Spawn(thing, cell, map, rot, WipeMode, respawningAfterLoad)` Needs
- Pass `respawningAfterLoad: true` (just like `Map.FinalizeLoading()`) so:
  - `Filth.SpawnSetup` preserves `growTick`/`disappearAfterTicks` instead of resetting to `TicksGame`.
  - `Plant.SpawnSetup` skips `CheckMakeLeafless()`.
  - `Pawn.SpawnSetup` skips first-spawn unfogging, `UpdateGreatestPopulation`, `RemoveDiedThoughts`, and `pather.ResetToCurrentPosition()`.
  - `Building.SpawnSetup` skips auto-prison-cell conversion and `AutoHomeAreaMaker` (note: `Building.SpawnSetup` still calls `SnowGrid.SetDepth(c, 0f)` if `!SnowGrid.CanCoexistWithSnow(def)`).
- **Critical `GenSpawn.Spawn` traps:**
  1. **`randomizeRotationOnSpawn`:** `GenSpawn.Spawn` overrides `rot = Rot4.Random` if `newThing.def.randomizeRotationOnSpawn` is `true`! Save `var savedRot = thing.Rotation;` and set `thing.Rotation = savedRot` after (or guard `randomizeRotationOnSpawn` when restoring).
  2. **Spawn order (`Building` before `Item`):** When `Current.ProgramState == ProgramState.Playing`, `GenSpawn.Spawn` enforces `loc.GetItemCount(map) < loc.GetMaxItemsAllowedInCell(map)` and scatters/destroys excess items. Spawn `Building`s (like shelves) **before** `Item`s, matching `Map.FinalizeLoading()`.
  3. **HP and `stackCount`:** Both are preserved on despawned `Thing`s (`DeSpawn` does not zero `stackCount`; `SpawnSetup` only clamps `stackCount <= def.stackLimit` and destroys if `stackCount == 0`).
  4. **Target slot cleanup:** Wipe/clear the recycled slot cleanly before spawning snapshot contents, then pass `WipeMode.Vanish` (never `WipeMode.FullRefund`).

**Recommendation:** Snapshot designations and grids first; despawn in reverse order (pawns/items/plants/filth/attachments before full edifices/walls) with `DestroyMode.Vanish` while suppressing `Notify_FogBlockerRemoved`, `Notify_RoofHolderDespawned`, and `MessageBedLostAssignment` (and recording bed metadata). Restore with `GenSpawn.Spawn(thing, localCell, map, thing.Rotation, WipeMode.Vanish, respawningAfterLoad: true)`, spawning buildings before items and restoring `thing.Rotation` if `def.randomizeRotationOnSpawn`.

---

## 5. Zones, Areas, and Designations

- **Zones (`Verse.ZoneManager` & `Verse.Zone`):**
  - `ZoneManager` maintains `List<Zone> allZones` and `Zone[] zoneGrid` (`NumGridCells`). Each `Zone` holds `List<IntVec3> cells`, `ID`, `label`, `baseLabel`, `color`, `hidden` (plus `Zone_Stockpile.settings` / `Zone_Growing.plantDefToGrow`, `allowSow`, `allowCut`).
  - **Trap:** `Zone.RemoveCell(c)` removes `Zone` (`Deregister()`) if `cells.Count == 0`, and `Zone.CheckContiguous()` splits/deletes disconnected parts! When a chunk unloads, we cannot just leave cells in `Zone.cells` (they point to the recycled slot!) or blindly `RemoveCell` without saving metadata, because a stockpile spanning a chunk border would lose its `Zone` identity or split if trimmed naively.
- **Areas (`Verse.AreaManager` & `Verse.Area`):**
  - `AreaManager` holds `List<Area> areas` (Home, BuildRoof, NoRoof, SnowClear, PollutionClear, `Area_Allowed`). Each `Area` stores `BoolGrid innerGrid` (`NumGridCells`) indexed by `Map.cellIndices.CellToIndex(c)`.
- **Designations (`Verse.DesignationManager` & `Verse.Designation`):**
  - `DesignationManager` stores `DefMap<DesignationDef, List<Designation>> designationsByDef`, `List<Designation>[] designationsAtCell`, and `Dictionary<Thing, List<Designation>> thingDesignations`.
  - `Designation` holds `DesignationDef def`, `LocalTargetInfo target` (either a `Thing` reference via `Scribe_TargetInfo` or an `IntVec3 cell`), and `ColorDef colorDef`.
  - Note: in 1.7, `DesignationDefOf.Plan` is migrated on load to `Verse.PlanManager` / `Verse.Plan` (`List<IntVec3> cells`, `Plan[] planGrid`).

**Recommendation:**
- **Areas:** Store one bit-packed `bool[]` (`DataExposeUtility.LookBoolArray`) per relevant `Area` (identified by `area.ID` or type + label) for the 2,500 chunk cells; clear those bits in the map's `Area` on unload and set them back on load.
- **Zones (and Plans):** For each chunk cell that belongs to a `Zone`, record `(localIndex, zoneID)` plus a lightweight zone descriptor (`Zone` subclass / `StorageSettings` / `plantDefToGrow` / `label` / `color`) in case the whole zone leaves the window and gets deregistered; on unload remove the chunk's cells from the active `Zone`, and on load re-attach to the existing `Zone` by `ID` (or recreate it if deregistered) without calling `CheckContiguous()` across unloaded borders.
- **Designations:** Before despawning chunk things, extract every `Designation` whose `target.Cell` (or `target.Thing.Position`) lies in the chunk (`DesignationManager.RemoveDesignation` it from the active map), convert cell targets to chunk-local `(lx, lz)`, and save them (with `Scribe_TargetInfo` for `Thing`-targeted designations, which resolves via `LoadedObjectDirectory` if saved/loaded). On chunk load, re-add via `DesignationManager.AddDesignation` after spawning things.
