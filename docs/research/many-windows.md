# Multi-map mechanics in RimWorld 1.7 (build 1.7.5005)

Research for Milestone 3 (multiple 750x750 window `Map` instances). Every type and member below was verified in `Assembly-CSharp.dll` via `ilspycmd` or Core XML defs.

---

## 1. Moving a colonist between live maps

Vanilla precedents: `JobDriver_EnterPortal.MakeNewToils` (direct `DeSpawnOrDeselect` -> `GenSpawn.Spawn` between two live maps) and `GravshipPlacementUtility.PlaceGravshipInMap` (`SpawnPawns` after gravship capture).

### What `Pawn.DeSpawn` / `Thing.DeSpawn` do
- **Jobs:** Calls `jobs.StopAll()` *only if* `jobs?.curJob != null`. `StopAll` ends the current job, calls `ClearQueuedJobs()`, and releases reservations. **Trap:** if `curJob == null` while `jobs.jobQueue` or `mindState.priorityWork` is non-empty, `Pawn.DeSpawn` leaves them populated (`JobDriver_EnterPortal` explicitly calls `pawn.mindState.priorityWork.ClearPrioritizedWorkAndJobQueue()`).
- **Pather & reservations:** `pather?.StopDead()`, `ClearAllReservations(releaseDestinationsOnlyIfObsolete: false)`, `roping?.Notify_DeSpawned()`, `meleeVerbs?.Notify_PawnDespawned()`, `mechanitor?.Notify_DeSpawned(mode)`.
- **Selection:** `Thing.DeSpawn` calls `Find.Selector.Deselect(this)` and `Find.MainButtonsRoot.tabs.Notify_SelectedObjectDespawned()`. `Thing.DeSpawnOrDeselect()` returns `bool` indicating whether the thing was selected.
- **Map lists & ColonistBar:** Calls `map.mapPawns.DeRegisterPawn(this)`, which triggers `MainTabWindowUtility.NotifyAllPawnTables_PawnsChanged()` and `Find.ColonistBar.MarkColonistsDirty()`. `Thing.DeSpawn` sets `mapIndexOrState = -1` and deregisters from `spawnedThings`, `listerThings`, `thingGrid`, regions, and `Find.TickManager`.
- **Mood / needs / thoughts:** `Pawn.DeSpawn` calls `needs?.mood?.thoughts.situational.Notify_SituationalThoughtsDirty()`. `MemoryThoughtHandler.memories` are preserved. `Need_RoomSize.SpacePerceptibleNow` queries `pawn.Map` dynamically.
- **What `Pawn.DeSpawn` does NOT reset (watch out):**
  - `drafter.Drafted` and `drafter.FireAtWill` are kept (note setting `Pawn_DraftController.Drafted = false` drops carried items if `!value`; `JobDriver_EnterPortal` captures `Drafted`/`FireAtWill` before `DeSpawn` and re-applies after `Spawn`).
  - `carryTracker.CarriedThing` stays in `carryTracker.innerContainer`. Its `MapHeld` resolves via `ParentHolder` (`Pawn_CarryTracker` -> `Pawn`) once spawned on `otherMap`.
  - `pawn.lord`: **not cleared.** If the pawn belongs to a `Lord` on `mapA`, `Lord.Cleanup` / `LordToil.UpdateAllDuties` will reference `mapA` cross-map. Call `pawn.GetLord()?.Notify_PawnLost(pawn, PawnLostCondition.ExitedMap)` (check `LordJob.ShouldRemovePawn` if a custom/ritual lord rejects removal).
  - `playerSettings.allowedAreas`: `Dictionary<Map, Area>` keyed by `Map`. On `otherMap`, `AreaRestrictionInPawnCurrentMap` returns `null` (unrestricted) until explicitly mapped to an `Area` on `otherMap`.
  - `ownership` (`OwnedBed`, `AssignedThrone`, `AssignedMeditationSpot`, `AssignedDeathrestCasket`, `AssignedGrave`): **not unclaimed** by `DeSpawn` (only `MapDeiniter.CleanUpAndPassToWorld` calls `ownership.UnclaimAll()`). Cross-map bed references stay valid until unclaimed or destroyed.

### What `Pawn.SpawnSetup(map, respawningAfterLoad: false)` does
- `Thing.SpawnSetup` sets `mapIndexOrState = (sbyte)Find.Maps.IndexOf(map)`, registers in grids/regions/tick lists, marks `ColonistBar` dirty, and fires `"Spawned"` quest signals (unless `Thing.BeingTransportedOnGravship`).
- `Pawn.SpawnSetup` removes from `Find.WorldPawns` if present, calls `PawnComponentsUtility.AddComponentsForSpawn(this)`, checks `PawnUtility.InValidState(this)`, calls `pather.ResetToCurrentPosition()`, `Map.mapPawns.RegisterPawn(this)`, `FloodFillerFog.FloodUnfog(Position, map)` (and again in `ExecuteWhenFinished`), `Find.GameEnder.CheckOrUpdateGameOver()`, and `PawnDiedOrDownedThoughtsUtility.RemoveDiedThoughts(this)`.

### Minimal safe move sequence
Do **not** call `Pawn.ClearMind_NewTemp()` unless you intentionally want to wipe `mindState.duty`, `mentalStateHandler`, `mentalBreaker`, and `enemyTarget`. Instead:
1. `bool wasSelected = pawn.DeSpawnOrDeselect();`
2. `pawn.jobs?.StopAll();` (handles `curJob == null` with non-empty `jobQueue`)
3. `pawn.mindState?.priorityWork?.ClearPrioritizedWorkAndJobQueue();`
4. `pawn.GetLord()?.Notify_PawnLost(pawn, PawnLostCondition.ExitedMap);`
5. `GenSpawn.Spawn(pawn, cell, otherMap, pawn.Rotation, WipeMode.Vanish, respawningAfterLoad: false);`
6. Remap `pawn.playerSettings.AreaRestrictionInPawnCurrentMap` to the target map's twin `Area` (if any); if `wasSelected && otherMap == Find.CurrentMap`, re-select `Find.Selector.Select(pawn, playSound: false)`.

---

## 2. Creating a new map mid-game

### Sequence
1. `var parent = (MapParent)WorldObjectMaker.MakeWorldObject(def);` (sets `def`, `ID`, `creationGameTicks`, `PostMake()`).
2. `parent.Tile = tile;` (**must** be a valid `PlanetTile` before `Add`; `WorldObjectsHolder.Add` logs an error and forces tile 0 if invalid, and `WorldObject.SpawnSetup` calls `Tile.Layer.FastTileFinder.DirtyTile(Tile)`).
3. `parent.SetFaction(Faction.OfPlayer);` (requires `def.canHaveFaction == true`).
4. `Find.WorldObjects.Add(parent);` (calls `SpawnSetup()` and `PostAdd()`).
5. `Map map = MapGenerator.GenerateMap(size, parent, parent.MapGeneratorDef, parent.ExtraGenStepDefs, extraInitBeforeContentGen);`
   - Allocates `map.uniqueID`, calls `ConstructComponents()`, `Current.Game.AddMap(map)`, `map.areaManager.AddStartingAreas()`, runs `GenStep`s, `Find.Scenario.PostMapGenerate(map)`, `map.FinalizeInit()`, `MapComponentUtility.MapGenerated(map)`, and `parent.PostMapGenerate()`.

### Same-tile constraints
- `WorldObjectsHolder.Add` only rejects adding the same `WorldObject` reference twice (`worldObjects.Contains(o)`).
- However, `SettleInEmptyTileUtility.CanCreateMapAt(tile)` returns `false` if `Find.WorldObjects.AnyMapParentAt(tile)`, `Current.Game.FindMap(tile) != null`, or any object at `tile` has `!item.def.canHaveMap`.
- `Current.Game.FindMap(PlanetTile)` and `Find.WorldObjects.MapParentAt(PlanetTile)` return only the **first** match, and `MapGenerator.GenerateMap` seeds `Rand.Seed` from `parent.Tile.GetHashCode()` (when `!isPocketMap`). Give each window `MapParent` a distinct unoccupied `PlanetTile`.

### Avoiding auto-removal
- `MapParent.TickInterval` calls `CheckRemoveMapNow()`, which removes the map if `ShouldRemoveMapNow(out bool alsoRemoveWorldObject)` returns `true`.
- Base `MapParent.ShouldRemoveMapNow` returns `false` (unlike `Camp`, `Site`, and `CaravansBattlefield`, which return `true` when `!Map.mapPawns.AnyPawnBlockingMapRemoval`). Using `MapParent` (or a subclass returning `false`) prevents auto-removal.

### Minimal `WorldObjectDef` XML
- `WorldObjectDef.ConfigErrors()` errors if `expandMore` is `true` without `expandingIcon = true`.
- `WorldDrawLayer_WorldObjects.Regenerate()` logs `Log.ErrorOnce("... returned null material.")` if `useDynamicDrawer == false` and `texture` is empty.
- `WorldObject.ExpandingIconColor` throws `NullReferenceException` if `expandingIcon == true`, `expandingIconColor` is unset, and `texture` is empty (`Material.color`).

```xml
<WorldObjectDef>
  <defName>OpenWorld_Window</defName>
  <label>colony region</label>
  <description>An active region of the world.</description>
  <worldObjectClass>RimWorld.Planet.MapParent</worldObjectClass>
  <texture>World/WorldObjects/Camp</texture>
  <expandingIcon>true</expandingIcon>
  <expandingIconTexture>World/WorldObjects/Expanding/Camp</expandingIconTexture>
  <expandingIconPriority>10</expandingIconPriority>
  <canBePlayerHome>true</canBePlayerHome>
</WorldObjectDef>
```
*(Textures `World/WorldObjects/Camp` and `World/WorldObjects/Expanding/Camp` exist in Core `WorldObjects.xml`.)*

---

## 3. Removing a map mid-game

### Required order (important!)
1. **Evacuate first:** Move pawns and chunks out before removal. `MapDeiniter.PassPawnsToWorld` despawns any remaining `map.mapPawns.AllPawns`, runs `CleanUpAndPassToWorld` (`ownership.UnclaimAll()`, `guest.SetGuestStatus(null)`, removes mech `Overseer` relation, `Find.WorldPawns.PassToWorld`), gives `Lost` thoughts, sends `"LeftMap"` quest signals, and sends a `"Pawns lost"` letter if `notifyPlayer == true`.
2. **Switch `CurrentMap` before removal** if `map == Find.CurrentMap`:
   - `Game.DeinitAndRemoveMap` checks if the removed map was `CurrentMap`; if so, it sets `CurrentMap = maps[0]` (or `null`) **and unconditionally sets `Find.World.renderer.wantedMode = WorldRenderMode.Planet`**, kicking the camera to the world map.
   - Setting `Current.Game.CurrentMap = survivorMap` *before* `DeinitAndRemoveMap` triggers `MapInterface.Notify_SwitchedMap()`, which cleanly clears `Find.Selector`, `Targeter`, `DesignatorManager`, `Designator_AreaAllowed`, and moves `CameraDriver` to `survivorMap.rememberedCameraPos` without entering Planet view.
3. **Call `Current.Game.DeinitAndRemoveMap(map, notifyPlayer: false)` *before* `mapParent.Destroy()`:**
   - `MapParent.Destroy()` loops over `Map.listerThings.AllThings` calling `Thing.Notify_LeftBehind()` (firing `"LeftBehind"` quest signals) if `Map != null`.
   - `MapParent.PostRemove()` calls `Current.Game.DeinitAndRemoveMap(Map, notifyPlayer: true)` if `HasMap` is still `true`.
   - Removing the map first with `notifyPlayer: false` ensures `HasMap == false` when `mapParent.Destroy()` runs.
4. **Call `mapParent.Destroy()`** (removes from `Find.WorldObjects`, updates `WorldSelector` and `FastTileFinder`).

`MapDeiniter.Deinit` and `Game.DeinitAndRemoveMap` handle the rest: `Pawn_PlayerSettings.Notify_MapRemoved`, weather/sound sustainers, `areaManager.Notify_MapRemoved()`, `lordManager.Notify_MapRemoved()`, `deferredSpawner`, `Find.Anomaly`, `Find.TickManager.RemoveAllFromMap`, `NotifyEverythingWhichUsesMapReference` (calls `Notify_MyMapRemoved` and `DecrementMapIndex()` on `spawnedThings`, `District`s, and `Region`s of higher-index maps), `Find.Archive`, `Find.Storyteller.incidentQueue`, `Find.ColonistBar.MarkColonistsDirty()`, `MapComponentUtility.MapRemoved`, `Find.Scenario.MapRemoved`, child `PocketMapParent`s, and `map.Dispose()`.

---

## 4. Zones and areas across maps

- **Game-wide unique IDs:** `Zone` ctor calls `Find.UniqueIDsManager.GetNextZoneID()`; `Area` ctor calls `Find.UniqueIDsManager.GetNextAreaID()`. `UniqueIDsManager` lives on `Game`, so IDs are unique across all maps.
- **Copying `Zone_Stockpile` / `Zone_Growing`:**
  - Stockpile: `var z = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, targetMap.zoneManager); z.settings.CopyFrom(src.settings); z.label = src.label; z.color = src.color; targetMap.zoneManager.RegisterZone(z);` then `z.AddCell(c)`. (Set `z.label` after construction because `Zone` ctor assigns `zoneManager.NewZoneName(baseName)`.)
  - Growing: `var g = new Zone_Growing(targetMap.zoneManager) { label = src.label, color = src.color, allowSow = src.allowSow, allowCut = src.allowCut }; g.SetPlantDefToGrow(src.PlantDefToGrow); targetMap.zoneManager.RegisterZone(g);`
- **Default areas & `Area_Allowed`:**
  - `AreaManager.AddStartingAreas()` adds `Area_Home`, `Area_BuildRoof`, `Area_NoRoof`, `Area_SnowOrSandClear`, plus `Area_PollutionClear` (if `ModsConfig.BiotechActive`), and 1 `Area_Allowed` (unless `map.wasSpawnedViaGravShipLanding`).
  - Access by type via `map.areaManager.Get<T>()` (or properties `Home`, `BuildRoof`, `NoRoof`, `SnowOrSandClear`, `PollutionClear`).
  - Create custom `Area_Allowed`: `map.areaManager.TryMakeNewAllowed(out Area_Allowed area)` (respects `AreaManager.MaxAllowedAreas = 10`), then `area.SetLabel(src.Label); area.SetColor(src.Color);` (or `new Area_Allowed(map.areaManager, label)` + `areas.Add` to bypass the cap).
- **Bills when a zone is deleted:**
  - `BillUtility.Notify_ZoneRemoved` **does not exist in 1.7**; it is `BillUtility.Notify_ISlotGroupRemoved(ISlotGroup group)` (called from `Zone_Stockpile.PostDeregister()`).
  - It iterates `BillUtility.GlobalBills()` across *all* maps and calls `bill.ValidateSettings()`.
  - `Bill_Production.ValidateSettings()` validates `storeGroup` and `includeGroup` via `IsZoneValid(Zone_Stockpile)`: if the zone is not in the bill's `Map.zoneManager.AllZones` (matching reference or `zone.ID`), it nulls the group, resets `BillStoreModeDefOf.SpecificStockpile` to `BillStoreModeDefOf.DropOnFloor`, and sends `MessageBillValidationIncludeZoneDeleted`.
  - **Consequence:** when moving a workbench/zone to another map, remap `storeGroup` / `includeGroup` to the target map's twin `SlotGroup` (as `GravshipUtility.UpdateBillDestinations` does).

---

## 5. Performance & map-count limits

- **Hard limit of 128 maps:** `Game.AddMap` rejects `maps.Count > 127` (`sbyte.MaxValue`) because `Thing.mapIndexOrState`, `Game.currentMapIndex`, `District.mapIndex`, and `Region.mapIndex` are `sbyte`. (`Prefs.MaxNumberOfPlayerSettlements` only gates `SettleUtility.PlayerSettlementsCountLimitReached`, not `AddMap`.)
- **Scaling with map count (`N` 750x750 maps):**
  - `Map.MapPreTick`, `Map.MapPostTick`, and `Map.MapUpdate` run on **every** loaded map, even with 1 pawn. Expensive per-cell/per-map work includes `SteadyEnvironmentEffects.SteadyEnvironmentEffectsTick`, `WildPlantSpawner.WildPlantSpawnerTick`, `WildAnimalSpawner.WildAnimalSpawnerTick` (every 1213 ticks), `WeatherManager` / `WeatherDecider`, `MapTemperature`, `WaterBodyTracker`, and `RegionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms()` (every frame in `MapUpdate`).
  - `Storyteller.MakeIncidentsForInterval` evaluates `StorytellerComp`s per target in `AllIncidentTargets` (`Find.Maps` + player `Caravan`s + `Find.World`) every 1000 ticks.
  - `TickList` (`Normal`/`Rare`/`Long`) and `ColonistBar` scale mostly with total things/pawns, though `AlertsReadout` has alerts scanning `Find.Maps`. `Map.Dispose` calls `Resources.UnloadUnusedAssets()`.

---

## 6. Two player maps: incidents, game-over, and `Find.CurrentMap` UI

- **`GameEnder.CheckOrUpdateGameOver()`:** Scans all `Find.Maps` (`FreeColonistsSpawnedOrInPlayerEjectablePodsCount`, carried colonists), caravans, pods, and borrowed colonists. Having 0 colonists on one map is safe as long as another map has a free colonist (never leave 0 colonists across *all* maps/caravans simultaneously outside `DeSpawn`->`Spawn`).
- **Storyteller / raids (`Map.IsPlayerHome` & `IncidentTargetTags`):**
  - `Map.IsPlayerHome` is `true` when `parent.Faction == Faction.OfPlayer && parent.def.canBePlayerHome`.
  - Plain `MapParent` only yields `def.IncidentTargetTags` + comp tags (unlike `Settlement`, which injects `Map_PlayerHome`).
  - **Surprise:** If *both* windows have `Map_PlayerHome`, `StorytellerComp_OnOffCycle` and `StorytellerComp_CategoryMTB` run **independently per `IIncidentTarget`** (`IncidentCycleUtility` hashes `target.ConstantRandSeed = map.uniqueID ^ 0xFDA252`, and `StoryState.lastThreatBigTick` is per-map). That doubles raid/event frequency, each scaled to local `Map.PlayerWealthForStoryteller` + local `PlayerPawnsForStoryteller`. Conversely, omitting `Map_PlayerHome` disables home incidents on secondary windows. (`StorytellerComp_ClassicIntro` targets only the first `IsPlayerHome` map.)
  - `DateNotifier.FindPlayerHomeWithMinTimezone()` picks the `IsPlayerHome` map with lowest timezone for season messages.
- **`Find.CurrentMap`-dependent UI:**
  - `MainTabWindow_PawnTable` (`Work`, `Schedule`, `Assign`, `Animals`, `Mechs`) filters `Pawns => Find.CurrentMap.mapPawns.FreeColonists` — players only see the active window's pawns.
  - `ColonistBar` groups entries by `Map` (`SortBy(!x.IsPlayerHome, x.uniqueID)`), draws group frames when `groupsCount >= 2`, and dims off-map colonists (`EntryInAnotherMapAlpha = 0.4f`).
  - `GlobalControls` (weather, mouse temp, `gameConditionManager.DoConditionsUI`), `ResourceReadout`, `MapInterface` overlays (`Area.MarkForDraw`, zones, `Dialog_MapSearch`) only show `Find.CurrentMap`.
  - Switching `Current.Game.CurrentMap` calls `MapInterface.Notify_SwitchedMap()`, which clears `Selector`, `Targeter`, `DesignatorManager`, and jumps the camera to `rememberedCameraPos`.
