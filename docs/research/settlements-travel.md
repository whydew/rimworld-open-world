# RimWorld 1.7 Settlements & Fast Travel Research

Source of truth: `Assembly-CSharp.dll` (RimWorld 1.7.5005, Waylith/.NET 10) inspected with `ilspycmd`, plus vanilla `Data/*/Defs` XMLs.

---

## 1. Running BaseGen `settlement` at Runtime on a Live Map

Vanilla invokes BaseGen via `RimWorld.GenStep_Settlement.ScatterAt`, which pushes `"settlement"` (`RimWorld.BaseGen.SymbolResolver_Settlement`) onto `RimWorld.BaseGen.BaseGen`. Running it inside a 50×50 chunk (~34–38 × 34–38 rect) on an already-generated, live, ticking 750×750 player map works if the following mapgen-time dependencies and live-map side effects are handled.

### MapGenerator state (`Verse.MapGenerator`)
- **`MapGenerator.data`**: `private static Dictionary<string, object>` initialized inline (`new Dictionary<string, object>()`), never `null`.
- **`"SettlementRect"`**: `GenStep_Settlement.ScatterAt` calls `MapGenerator.SetVar("SettlementRect", cellRect)`, which `SymbolResolver_Settlement` and its child resolvers do **not** read.
- **`"UsedRects"`**: `SymbolResolver_EmptyRoom` calls `MapGenerator.GetOrGenerateVar<List<CellRect>>("UsedRects").Add(rp.rect)` (creating a `List<CellRect>` in `data` if absent). Because `MapGenerator.ClearWorkingData()` only runs inside `MapGenerator.GenerateMap` / `GenerateContentsIntoMap`, runtime calls leave `"UsedRects"` in `MapGenerator.data` across chunks and saves (and `GenerateLandingPadNearby` checks `MapGenerator.TryGetVar<List<CellRect>>("UsedRects", out ...)`). Reset/clear `"UsedRects"` before and after calling `BaseGen.Generate()`.
- **`"SpawnRect"`**: only read by `GenStep_SettlementPawnsLoot` / `BaseGenUtility.ScatterSentryDronesInMap`, not by `"settlement"`.
- **`MapGenerator.rootsToUnfog`**: `SymbolResolver_EmptyRoom` only appends to `rootsToUnfog` when `rp.addRoomCenterToRootsToUnfog == true && Current.ProgramState == ProgramState.MapInitializing`. On a live map (`ProgramState.Playing`) and for `"settlement"`, it is untouched.
- **Def table**: `Verse.PlayDataLoader` calls `BaseGen.Reset()` once at startup to populate `rulesBySymbol`; no runtime reset is needed.

### `BaseGen.globalSettings` (`RimWorld.BaseGen.GlobalSettings`)
- `BaseGen.Generate()` calls `globalSettings.ClearResult()` at start and `globalSettings.Clear()` in its `finally` block (resetting `map`, `min*`, `required*`, `maxFarms = -1`, `mainRect = CellRect.Empty`, and all `basePart_*` counters to 0).
- `BaseGen.Generate()` guards against reentrancy via `working` (`Log.Error` if already running) and sets `globalSettings.mainRect` from the first popped stack element's `rp.rect` (used by `BasePart_*` coverage checks for farms, power plants, batteries, and breweries).
- Fields `GenStep_Settlement.ScatterAt` sets before `BaseGen.Generate()`:
  - `BaseGen.globalSettings.map = map` (required; non-null).
  - `BaseGen.globalSettings.minBuildings = 1;` (vanilla uses `1 + requiredGravcoreRooms`).
  - `BaseGen.globalSettings.minBarracks = 1;`
  - For `faction == Faction.OfEmpire`: `minThroneRooms = 1; minLandingPads = 1;`.

### `Rand`, `Faction`, and `map.Parent`
- **`Rand`**: `BaseGen.Generate()` wraps every popped symbol's `Resolve(toResolve)` in `using (Rand.Block(globalSettings.map.NextGenSeed))`, where `Map.NextGenSeed` is `HashCode.Combine(TileInfo.tile.Valid ? TileInfo.tile.GetHashCode() : uniqueID, generatedId++, Find.World.info.Seed)`. Outer `Rand` state is preserved, and `map.generatedId` advances (serialized on `Map`). Wrap any pre-`Generate()` `Rand` calls (e.g. `34..38` size) in `Rand.PushState(chunkSeed) / Rand.PopState()`.
- **`Faction`**: Always supply an explicit non-null `rp.faction`. `SymbolResolver_Settlement` uses `rp.faction ?? Find.FactionManager.RandomEnemyFaction()`, and `SymbolResolver_SinglePawn` accesses `result.deactivated` without null-checking. `SymbolResolver_Settlement` / `SinglePawn` / `MannedMortar` / `TerrorBuildings` pass `map.Tile` to `PawnGenerationRequest` / `PawnGroupMakerParms.tile`, which is safe even though `map.Parent` is the player; none of the `"settlement"` resolvers read `map.ParentFaction` or `map.IsPlayerHome`.

### Lords created by `"settlement"`
- **Main garrison lord**: `SymbolResolver_Settlement` creates `LordMaker.MakeNewLord(faction, new LordJob_DefendBase(faction, rp.rect.CenterCell, 25000, rp.attackWhenPlayerBecameEnemy == true), map)` (unless `rp.singlePawnLord` is supplied) and assigns all `pawnGroup` pawns to it.
- **Mortar gunners**: `SymbolResolver_EdgeDefense` (when `edgeDefenseWidth` is 3 or 4 and `faction.def.techLevel >= TechLevel.Industrial`) pushes `"edgeMannedMortar"`, and `SymbolResolver_MannedMortar` creates a **separate** `Lord` per mortar via `LordMaker.MakeNewLord(faction, new LordJob_ManTurrets(), map)`.
- **Recreating `LordJob_DefendBase` later** (e.g. when restoring a stored settlement chunk):
  ```csharp
  // Constructor: LordJob_DefendBase(Faction faction, IntVec3 baseCenter, int delayBeforeAssault, bool attackWhenPlayerBecameEnemy = false)
  Lord lord = LordMaker.MakeNewLord(
      faction,
      new LordJob_DefendBase(faction, chunkCenterCell, 25000, attackWhenPlayerBecameEnemy: false),
      map,
      lordlessFactionPawns);
  ```

### Live-map rebuilds & side effects (regions, power, roofs, fog)
- **Regions & rooms**: On a live map, `map.regionAndRoomUpdater.Enabled` is `true`. Queries like `c.GetRegion(map)` (`SymbolResolver_OutdoorLighting`), `c.GetDistrict(map)` (`SymbolResolver_EnsureCanReachMapEdge`), and `map.reachability.CanReachMapEdge(...)` call `RegionGrid.GetValidRegionAt`, which runs `TryRebuildDirtyRegionsAndRooms()` synchronously. Still, call `map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms()` right after `BaseGen.Generate()` so final placements (`edgeDefense`, `outdoorLighting`, `lootScatter`) leave clean regions/rooms immediately.
- **Power**: `GenSpawn.Spawn` queues transmitter/connector actions in `map.powerNetManager`. Call `map.powerNetManager.UpdatePowerNetsAndConnections_First()` right after `BaseGen.Generate()` if power nets must be active before the next `MapUpdate()`.
- **Roofs & rock clearing pitfalls (`Building.DeSpawn`)**:
  - `SymbolResolver_Roof` calls `map.roofGrid.SetRoof(item, def)` (dirties `MapMeshFlagDefOf.Roofs`, `glowGrid`, and `roofGrid.Drawer`).
  - **Pitfall 1 (Roof collapse)**: `SymbolResolver_Settlement` does **not** clear roofs (`SymbolResolver_Roof` skips already-roofed cells). If `SymbolResolver_Clear` / `EdgeWalls` destroys natural rock (`def.holdsRoof`) under `RoofRockThin`/`RoofRockThick` while `Current.ProgramState == ProgramState.Playing`, `Building.DeSpawn` calls `RoofCollapseCellsFinder.Notify_RoofHolderDespawned`, which queues unsupported overhead rock to collapse onto the settlement on the next tick. Clear non-constructed roofs (or all roofs) in the rect before BaseGen if generating over mountains.
  - **Pitfall 2 (`"Area revealed"` letter)**: Destroying fog-blocking rock (`def.MakeFog`) during `ProgramState.Playing` calls `map.fogGrid.Notify_FogBlockerRemoved`, which runs `FloodUnfogAdjacent` and can send a `"LetterLabelAreaRevealed"` letter if adjacent cells are unfogged while neighboring cells are fogged. Ensure uniform fog state (or clear rock before BaseGen while `fogGrid` is consistent).
- **Map meshes**: `GenSpawn.Spawn`, `TerrainGrid.SetTerrain`, and `RoofGrid.SetRoof` mark `mapDrawer` cells dirty incrementally; no whole-map rebuild is required.

### Map-edge & `CanReachMapEdge` assumptions
- **Do not use `GenStep_Settlement.CanScatterAt`**: it enforces `map.BoundsRect(12)` and `CanReachMapEdge`.
- **Inside `"settlement"`**:
  1. `SymbolResolver_EnsureCanReachMapEdge` (pushed by `Settlement`, `Doors`, `Farm`) calls `map.reachability.CanReachMapEdge(intVec, TraverseParms.For(TraverseMode.PassDoors))` on districts inside `rp.rect`. If unreachable from the **750×750 map edge**, it flood-fills outward through `Wall` and `isNaturalRock` buildings (even **outside `rp.rect` / across chunk boundaries!**) and destroys them + spawns `Door`s.
  2. `SymbolResolver_EdgeThing` (`edgeThingMustReachMapEdge = true` from `Settlement` → `edgeDefense` turrets) and `SymbolResolver_Settlement`'s `singlePawnSpawnCellExtraPredicate` both require `map.reachability.CanReachMapEdge(x, TraverseParms.For(TraverseMode.PassDoors))`. If the chunk is completely enclosed from the 750×750 map border by impassable terrain/water, turrets and defenders fail to spawn (`SymbolResolver_SinglePawn` dumps unspawned pawns into `Find.WorldPawns`).
- **`MapGenUtility.GenerateLoot` fallback**: if `rp.rect` has fewer standable item-free cells than loot items, `GenerateLoot` falls back to `CellFinder.RandomCell(map)` across the whole 750×750 map (not an issue for an open ~36×36 rect, unless filled solid).

### DLC & special resolvers
- **Royalty (`Faction.OfEmpire`)**:
  - `SymbolResolver_BasePart_Outdoors_Leaf_LandingPad` can resolve up to 1 `landingPad` (9×9) **inside** `rp.rect` even if `minLandingPads == 0` (its `CanResolve` checks `basePart_landingPadsResolved != 0 && >= minLandingPads`). That spawns a `ThingDefOf.Shuttle` + `TransportShip` that flies away after `300..3600` ticks.
  - **Do not call `GenStep_Settlement.GenerateLandingPadNearby`**: it places a 9×9 pad *outside* `rp.rect` (`rect.maxX + 1` etc.), which would spill 2 cells outside a 50×50 chunk for a centered 36×36 rect (7-cell margin).
  - `SymbolResolver_BasePart_Indoors_Leaf_ThroneRoom` also resolves for `Faction.OfEmpire` (same `!= 0` check; `minThroneRooms = 1` guarantees at least one).
- **Odyssey (`requiredGravcoreRooms`)**: `GlobalSettings.requiredGravcoreRooms` defaults to `0` (`Clear()` resets it), so `SymbolResolver_BasePart_Indoors_Leaf_Gravcore` never resolves (`0 >= 0` returns false).
- **Ideology**: `requiredWorshippedTerminalRooms` defaults to `0`, so `WorshippedTerminal` never resolves. `SymbolResolver_TerrorBuildings` *does* resolve when `ModsConfig.IdeologyActive` and `rp.faction.ideos?.PrimaryIdeo?.IdeoApprovesOfSlavery() == true` (spawning caskets with dead hostile-faction slaves).
- **Biotech**: `SymbolResolver_Unpollute` runs when `ModsConfig.BiotechActive`, expanding `rp.rect` by `Rand.Range(1, 4)` (1–4 cells outside `rp.rect`, still inside a 50×50 chunk for a centered 34–38 rect).

### Minimal safe call sequence
```csharp
// 1. Pre-clear MapGenerator.data["UsedRects"] and any natural roof in rect (prevents collapse/fog letters).
MapGenerator.SetVar("UsedRects", new List<CellRect>());

// 2. Configure BaseGen.globalSettings (BaseGen.Generate() clears it in finally).
RimWorld.BaseGen.BaseGen.globalSettings.map = map;
RimWorld.BaseGen.BaseGen.globalSettings.minBuildings = 1;
RimWorld.BaseGen.BaseGen.globalSettings.minBarracks = 1;
if (faction == Faction.OfEmpire)
{
    RimWorld.BaseGen.BaseGen.globalSettings.minThroneRooms = 1;
    RimWorld.BaseGen.BaseGen.globalSettings.minLandingPads = 1;
}

// 3. Push "settlement" and generate.
ResolveParams rp = new ResolveParams
{
    rect = settlementRect, // e.g. 34..38 centered in the 50x50 chunk
    faction = faction
};
RimWorld.BaseGen.BaseGen.symbolStack.Push("settlement", rp);
RimWorld.BaseGen.BaseGen.Generate();

// 4. Clean up MapGenerator.data and flush live-map systems immediately.
MapGenerator.SetVar("UsedRects", new List<CellRect>());
map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
map.powerNetManager.UpdatePowerNetsAndConnections_First();
```

---

## 2. Landmarks API in 1.7

- **Container**: `Find.World.landmarks` (`RimWorld.Planet.WorldLandmarks`), saved via `World.ExposeData` (always instantiated as `new WorldLandmarks()` if null; populated only when `ModsConfig.OdysseyActive`).
- **Enumeration**:
  - `Find.World.landmarks.landmarks` is `public Dictionary<PlanetTile, Landmark>`.
  - Indexer `Find.World.landmarks[PlanetTile]` and `Tile.Landmark` both return `Landmark` (or `null` / `null` if `!ModsConfig.OdysseyActive`).
- **Types**:
  - `RimWorld.Landmark`: `public LandmarkDef def`, `public string name`, `public bool isComboLandmark`.
  - `RimWorld.LandmarkDef`: `defName`, `LabelCap`, `category`, `iconTexturePath`, `drawType` (`Standard` or `TerrainMask`).
- **Layer**: Vanilla only runs `WorldGenStep_Landmarks` on `PlanetLayerDef` `Surface` (`Data/Core/Defs/PlanetLayerDefs/PlanetLayers.xml`), and `World.ExposeData` backfills landmarks on `Find.WorldGrid.Surface`. However, `WorldLandmarks.AddLandmark` accepts any `PlanetTile`/`PlanetLayer`, and `WorldDrawLayer_Landmarks` explicitly filters `if (planetLayer == tile.Layer)`. Filter by `tile.Layer == Find.WorldGrid.Surface` (or `tile.Layer.IsRootSurface`) when enumerating.
- **How names/labels are shown**:
  - There is **no** floating 3D world-map text mesh for landmarks (unlike `WorldFeatures` / `WorldFeatureTextMesh`).
  - `WorldInspectPane.GetLabel(Rect)` returns `Find.World.landmarks[SelectedTile].name` when a landmark tile is selected (`ModsConfig.OdysseyActive && Find.World.landmarks[SelectedTile] != null`).
  - `Dialog_WorldSearch` includes every `Find.World.landmarks.landmarks` entry and matches `landmark.name` and `landmark.def.label`.
  - Visuals are drawn by `WorldDrawLayer_Landmarks` (surface icon via `PrintQuadTangentialToPlanet`), `WorldDrawLayer_Terrain` (`TerrainMask`), and `ExpandableLandmarksUtility.ExpandableLandmarksOnGUI()` (zoomed-out 30px UI icon in `WorldInterface.WorldInterfaceOnGUI` when no `WorldObject` occupies the tile).

---

## 3. Settlements on the World

- **Enumeration**: `Find.WorldObjects.Settlements` (`List<Settlement>` on `RimWorld.Planet.WorldObjectsHolder`, or `Find.WorldObjects.AllSettlementsOnLayer(Find.WorldGrid.Surface)`).
- **Non-player filter**: `settlement.Faction != Faction.OfPlayer` (and `settlement.Faction != null`, though `Settlement.ExposeData` destroys settlements with a null faction).
- **Key `Settlement` (`RimWorld.Planet.Settlement : MapParent : WorldObject`) members**:
  - `Tile` (`PlanetTile`: `tileId` `int`, `Layer` `PlanetLayer`, `LayerDef` `PlanetLayerDef`).
  - `Name` (`string`, `nameInt`), `Label` (`nameInt ?? base.Label`), `LabelCap`, `HasName`.
  - `Faction` (`Faction`).
- **Surface layer**: `Find.WorldGrid.Surface` (`RimWorld.SurfaceLayer : PlanetLayer`), which has `IsRootSurface == true`, `LayerID == 0`, `Def == PlanetLayerDefOf.Surface`. Note `new PlanetTile(tileId)` defaults `layerId = 0` (`Surface`). Filter settlements with `s.Tile.Layer == Find.WorldGrid.Surface` (or `s.Tile.Layer.IsRootSurface`) if Orbit/other layers are present.

---

## 4. Custom World Overlay in 1.7

### How `WorldDrawLayer` instances are created
- `WorldDrawLayer` subclasses are **not** auto-discovered by reflection.
- **Per-planet-layer (`WorldDrawLayer : WorldDrawLayerBase`)**: `PlanetLayer.InitializeLayer()` iterates `PlanetLayerDef.worldDrawLayers` (`List<Type>`), creates each via `Activator.CreateInstance(type)`, calls `layer.Initialize(this)` (setting `planetLayer`), and adds it to `PlanetLayer.WorldDrawLayers`.
- **Global (`WorldDrawLayerBase`)**: `WorldGrid.InitializeGlobalLayers()` iterates `DefDatabase<GlobalWorldDrawLayerDef>.AllDefs` and instantiates `def.worldDrawLayer` into `WorldGrid.GlobalLayers` (does not set `planetLayer`).
- **Ways to register our layer**:
  1. **XML Patch (simplest vanilla pattern)**: Patch `PlanetLayerDef[defName="Surface"]/worldDrawLayers` to append `<li>OpenWorldNamespace.WorldDrawLayer_OpenWorld</li>` (see `Data/Core/Defs/PlanetLayerDefs/PlanetLayers.xml`).
  2. **Code-only**: Harmony postfix on `PlanetLayer.InitializeLayer()` (when `this.IsRootSurface`), instantiate the `WorldDrawLayer`, call `layer.Initialize(this)`, and add to `this.WorldDrawLayers`.

### Dirty flag & rebuild behavior (no loading screen!)
- Call `layer.SetDirty()`, `Find.WorldGrid.Surface.SetDirty<MyLayer>()`, or `Find.World.renderer.SetDirty<MyLayer>(Find.WorldGrid.Surface)`.
- **Important**: `WorldRenderer.ShouldRegenerateDirtyLayersInLongEvent` **only** returns `true` for `WorldDrawLayer_Terrain` (`if (worldDrawLayer.Dirty && worldDrawLayer is WorldDrawLayer_Terrain)`). Any custom `WorldDrawLayer` regenerates **inline** on the next `WorldDrawLayerBase.Render()` frame (`if (ShouldRegenerate) RegenerateNow();`, which sets `dirty = false` and runs `Regenerate().ExecuteEnumerable()`), with no `"GeneratingPlanet"` long-event screen.
- Override `VisibleWhenLayerNotSelected => false` and `VisibleInBackground => false` so it only renders when the Surface layer is active in planet view.

### Drawing inside `WorldDrawLayer.Regenerate()`
Good vanilla references:
- `WorldDrawLayer_SingleTile`: `GetTileVertices`, normal offset (`0.02f`), fan triangulation, `FinalizeMesh(MeshParts.All)`.
- `WorldDrawLayer_DebugNoise`: `new Material(WorldMaterials.VertexColorTransparent)` (`MatLoader.LoadMat("World/WorldVertexColorTransparent", 3545)`) + per-vertex `subMesh.colors.Add(Color32)` so multiple tint colors share one submesh.
- `WorldDrawLayer_Landmarks` / `WorldDrawLayer_Hills`: `WorldRendererUtility.PrintQuadTangentialToPlanet(...)`.

1. **Tinted tiles (explored chunks, 15×15 window ranges)**:
   - Call `LayerSubMesh subMesh = GetSubMesh(material)` (using `new Material(WorldMaterials.VertexColorTransparent)` or per-color `SolidColorMaterials.NewSolidColorMaterial(color, ShaderDatabase.WorldOverlayTransparent)`). `GetSubMesh` automatically opens a new `Mesh` when `verts.Count >= 40000`.
   - For each `PlanetTile` / `tileId`: `planetLayer.GetTileVertices(tileId, verts)`.
   - Push `verts[i] + verts[i].normalized * altOffset` (e.g. `0.015f`–`0.02f`), optional `subMesh.colors.Add(color)`, and fan triangles (`count + i + 2`, `count + i + 1`, `count` for `i = 0 .. verts.Count - 3`).
   - Call `FinalizeMesh(MeshParts.All)` at the end of `Regenerate()`.
2. **Marker/ring at arbitrary `(lonDeg, latDeg)`**:
   - Inverse of `PlanetLayer.LongLatOf` (with `r = planetLayer.Radius`, `100f` on Surface):
     ```csharp
     float lon = lonDeg * Mathf.Deg2Rad;
     float lat = latDeg * Mathf.Deg2Rad;
     float cosLat = Mathf.Cos(lat);
     Vector3 localPos = new Vector3(r * cosLat * Mathf.Sin(lon), r * Mathf.Sin(lat), -r * cosLat * Mathf.Cos(lon));
     ```
   - Print a tangential quad into a `LayerSubMesh` using `WorldRendererUtility.PrintQuadTangentialToPlanet(localPos, size, altOffset, subMesh)` (with a marker/ring texture `MaterialPool.MatFrom(tex, ShaderDatabase.WorldOverlayTransparent, color, 3560)`), or build a ring quad-strip using `WorldRendererUtility.GetTangentsToPlanet(localPos, out var first, out var second)`.

### Per-frame draw alternative
- If you prefer not to manage a `WorldDrawLayer`, a Harmony postfix on `WorldRenderer.DrawWorldLayers()` (guarded by `WorldRendererUtility.WorldSelected && Find.WorldGrid.Surface.IsSelected`) can call `WorldRendererUtility.DrawQuadTangentialToPlanet(...)` and `GenDraw.DrawWorldLineBetween(...)` (and `GenDraw.DrawWorldRadiusRing(PlanetTile, int, Material)` for tile-radius rings), or `WorldInterface.WorldInterfaceOnGUI()` can draw screen-space markers via `GenWorldUI.WorldToUIPosition(worldPos)` + `WorldRendererUtility.HiddenBehindTerrainNow(worldPos)`.
- **Recommendation**: Use a `WorldDrawLayer` for the explored/window tile meshes (cached on GPU, only rebuilt when exploration/windows/discovery change) and either `PrintQuadTangentialToPlanet` inside the same `WorldDrawLayer` or per-frame `DrawQuadTangentialToPlanet` for group markers and destination rings.

---

## 5. Colonist Gizmo Opening a `FloatMenu`

- **Simplest pattern**: Harmony postfix on `Pawn.GetGizmos()` (no XML `CompProperties` patch needed; `Pawn.GetGizmos()` also calls `base.GetGizmos()` → `ThingComp.CompGetGizmosExtra()` if a comp were ever preferred).
- Filter to `if (__instance.IsColonistPlayerControlled && __instance.Spawned)` (and any window/group check).
- Yield a `Verse.Command_Action`:
  - `Command.groupable` defaults to `true`, so identical `defaultLabel`, `icon`, `hotKey`, and `groupKey` automatically merge into a single gizmo when multiple colonists are selected (`Command.GroupsWith`).
  - Set `action = () => Find.WindowStack.Add(new FloatMenu(options))` (constructor `FloatMenu(List<FloatMenuOption> options)` or `FloatMenu(List<FloatMenuOption> options, string title, bool needSelection = false)`).
  - Build `options` with `new FloatMenuOption(label, () => DoFastTravel(dest))`; pass `action: null` for a disabled entry, or disable the whole `Command_Action` via `cmd.Disable(reason)`.

---

## 6. Hostile Threat Check

Verified signature on `RimWorld.GenHostility`:
```csharp
public static bool AnyHostileActiveThreatToPlayer(
    Map map,
    bool countDormantPawnsAsHostile = false,
    bool canBeFogged = false)
```
Delegates to `GenHostility.AnyHostileActiveThreatTo(map, Faction.OfPlayer, countDormantPawnsAsHostile, canBeFogged)`, scanning `map.attackTargetsCache.TargetsHostileToFaction(Faction.OfPlayer)` for non-fogged (unless `canBeFogged`), awake/active, reachable threats (`IsActiveThreatTo`).
