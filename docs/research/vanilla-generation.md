# RimWorld 1.7 Vanilla Map Generation Research

Source of truth: `Assembly-CSharp.dll` (RimWorld 1.7.5005, Waylith/.NET 10) inspected with `ilspycmd`.

---

## 1. World Tile Data & Layout in 1.7

### Class Layout (`Tile`, `SurfaceTile`, `PlanetTile`, Layers)
- `RimWorld.Planet.PlanetTile` (`readonly struct`): `tileId` (`int`), `layerId` (`int`, `< 0` or `0` resolves to `Find.WorldGrid.Surface`), `Tile`, `Layer`, `LayerDef`, `Valid`, implicit `int` ↔ `PlanetTile` conversions.
- `RimWorld.Planet.WorldGrid`: holds `SurfaceLayer surface` (`Surface`) and `Dictionary<int, PlanetLayer> planetLayers` (`PlanetLayers`). Indexers: `this[int tileID]` returns `SurfaceTile`; `this[PlanetTile tile]` returns `Tile`.
- `RimWorld.Planet.Tile`: base tile data:
  - `PrimaryBiome` (`BiomeDef`, backed by `biome`), `Biomes` (yields `biome` plus optional `TileMutatorWorker_MixedBiome.SecondaryBiome`).
  - `elevation` (`float`, default `100f`), `hilliness` (`Hilliness`), `HillinessLabel`, `HillinessForElevationGen`, `HillinessForOreGeneration` (mutators can override hilliness).
  - `temperature` (`float`, default `20f`), `MinTemperature`, `MaxTemperature`.
  - `rainfall` (`float`), `swampiness` (`float`), `pollution` (`float`), `feature` (`WorldFeature`), `tile` (`PlanetTile`).
  - `mutatorsNullable` / `Mutators` (`IList<TileMutatorDef>`).
  - `AnimalDensity` (`biome.animalDensity * mutators`), `PlantDensityFactor` (`mutators`), `IsCoastal` (`Find.World.CoastDirectionAt(tile) != Rot4.Invalid`), `WaterCovered` (`false` in base `Tile`).
- `RimWorld.Planet.SurfaceTile : Tile`: adds `potentialRoads` (`List<RoadLink>` of `{ PlanetTile neighbor; RoadDef road; }`), `potentialRivers` (`List<RiverLink>` of `{ PlanetTile neighbor; RiverDef river; }`), `riverDist` (`int`), `Roads` (`null` if `!PrimaryBiome.allowRoads`), `Rivers` (`null` if `!PrimaryBiome.allowRivers`), and overrides `WaterCovered => elevation <= 0f`.
- `RimWorld.SurfaceLayer : PlanetLayer`: stores compact `byte[]` worldgen arrays (`tileElevation`, `tileHilliness`, `tileTemperature`, `tileRainfall`, `tileSwampiness`, `tilePollution`, `tileFeature`, `tileRoad*`, `tileRiver*`, `tileMutator*`) and unpacks them into `SurfaceTile` instances in `RawDataToTiles()`.

### Tile Properties, Rivers, Roads, Rocks, Lat/Long
- **Biome / Elevation / Hilliness / Temp / Rainfall / Swampiness:** Read directly from `Find.WorldGrid[tileId]` (`SurfaceTile`).
- **Rivers / Roads:** `SurfaceTile.Rivers` / `SurfaceTile.Roads`, or `Find.WorldGrid.GetRiverDef(from, to)` / `GetRoadDef(from, to)` and `GetHeadingFromTo(from, to)`.
- **Rock types:** `Find.World.NaturalRockTypesIn(PlanetTile)` checks `tile.Tile.PrimaryBiome.forceRockTypes`; otherwise seeds `Rand.Seed = tile.GetHashCode()`, filters `DefDatabase<ThingDef>.AllDefs` for `IsNonResourceNaturalRock` allowed by `RockAllowedInBiome` (`!def.building.biomeSpecific` or in `PrimaryBiome.extraRockTypes`), and picks 2–3 (`Rand.RangeInclusive(2, 3)`).
- **Lat/Long of a tile:** `WorldGrid.LongLatOf(PlanetTile)` → `PlanetLayer.LongLatOf(int tileID)`: computes `tileCenter = GetTileCenter(tileID)` and returns `Vector2(Mathf.Atan2(x, -z) * 57.29578f, Mathf.Asin(y / Radius) * 57.29578f)` (`x` = longitude°, `y` = latitude°; `WorldGrid.PlanetRadius = 100f`).
- **Tile at given lat/long (no vanilla lookup):** Neither `WorldGrid` nor `PlanetLayer` has a lat/long → `PlanetTile` lookup (`PlanetLayer.FastTileFinder` only runs parallel `TileQueryParams` distance/biome/landmark scans over `CachedTileData`). `PlanetLayer` exposes `TilesCount`, `GetTileCenter(int)`, `GetTileVertices(int, List<Vector3>)`, `UnsafeVerts`, `UnsafeTileIDToVerts_offsets`, `UnsafeTileIDToNeighbors_offsets`, and `UnsafeTileIDToNeighbors_values`.

**Recommendation:** Read `SurfaceTile` fields and `Find.World.NaturalRockTypesIn(tile)` directly. For `GlobalGrid` lat/long → tile, build a one-time equirectangular raster (or neighbor-walking lookup using `GetTileCenter` / `GetTileNeighbors` on the 3D sphere `Vector3` at `Radius = 100f`) at world load.

---

## 2. `GenStep_ElevationFertility`

- **Exact fields / constants (`RimWorld.GenStep_ElevationFertility` & `RimWorld.MapGenTuning`):**
  - `ElevationFreqRange = [0.015f, 0.0225f]`, `ElevationOctaves = 3`.
  - `DetailFreqRange = [0.03f, 0.06f]`, `DetailStrengthRange = [5f, 10f]`, `DetailOctavesRange = [4, 5]`.
  - `WarpFreqRange = [0.01f, 0.02f]`, `WarpStrengthRange = [0f, 15f]`, `WarpOctavesRange = [3, 4]`.
  - `PreTurbulenceStretchRange = [1f, 1.15f]`, `PostTurbulenceStretchRange = [1f, 1.15f]`.
  - `FertilityFreq = 0.021f`.
  - `MapGenTuning`: `ThresholdElevationRock = 0.7f`; `ElevationFactorFlat = 0.8f`, `ElevationFactorSmallHills = 0.9f`, `ElevationFactorLargeHills = 1f`, `ElevationFactorMountains = 1.1f`, `ElevationFactorImpassableMountains = 1.2f`.
- **Vanilla algorithm:**
  1. Skips if `map.TileInfo.Mutators.Any(m => m.preventNaturalElevation)` (or sets `1f` if `map.generatorDef.isUnderground`).
  2. Builds `Perlin(ElevationFreq, 2.0, 0.5, 3, seed, QualityMode.High)` → `MapNoiseUtility.AddDisplacementNoise(detail)` → `Scale(preStretch, 1, 1)` → `Rotate(0, angle1, 0)` → `AddDisplacementNoise(warp)` → `Scale(postStretch, 1, 1)` → `Rotate(0, angle2, 0)` → `ScaleBias(0.5, 0.5)` → `Multiply(Const(hillinessFactor))`.
  3. Clamps to `0f` if `map.TileInfo.WaterCovered`; writes `MapGenerator.Elevation`.
  4. Fertility: `Perlin(0.021f, 2.0, 0.5, 6, seed, QualityMode.High)` → `ScaleBias(0.5, 0.5)`; writes `MapGenerator.Fertility`.
  5. Mountain threshold: `GenStep_RocksFromGrid` spawns rock where `elevation > 0.7f` (`MapGenTuning.ThresholdElevationRock`).
- **Reuse vs. reimplement:** `GenStep_ElevationFertility.Generate` writes whole-map `MapGenerator.Elevation`/`Fertility` with random per-map rotations/frequencies (`Rand.Range`). `Verse.Noise` (`Perlin`, `ScaleBias`, `Multiply`, `MapNoiseUtility.AddDisplacementNoise`) is reusable directly.

**Recommendation:** Reimplement as deterministic global-coordinate `Verse.Noise.ModuleBase` graphs seeded from `Find.World.info.Seed`, using fixed (not per-map random) frequencies/rotations and multiplying the `[0, 1]` base elevation by an interpolated/blended hilliness factor from the tile(s) under each cell. Keep `0.7f` as the mountain rock threshold.

---

## 3. `GenStep_Terrain` (Terrain, Beaches, Rivers, Roads)

- **Vanilla terrain (`RimWorld.GenStep_Terrain` & `RimWorld.MapGenUtility.TerrainFrom`):**
  1. Checks `BiomeDef.terrainPatchMakers` (`TerrainPatchMaker.TerrainAt(c, map, fertility)`): gates on `[minFertility, maxFertility]`, evaluates `Perlin(perlinFrequency, perlinLacunarity, perlinPersistence, perlinOctaves)`, maps via `TerrainThreshold.TerrainAtValue(thresholds, val)`. **Caveat:** if `minSize > 0`, `TerrainPatchMaker.TerrainAt` invokes `map.floodFiller.FloodFill` across the map.
  2. Checks elevation bands: `0.55f < elevation < 0.61f && !biomeDef.noGravel` → `biomeDef.gravelTerrain ?? TerrainDefOf.Gravel`; `elevation >= 0.61f` → `GenStep_RocksFromGrid.RockDefAt(c).building.naturalTerrain`.
  3. Otherwise `TerrainThreshold.TerrainAtValue(biomeDef.terrainsByFertility, fertility)` (fallback `TerrainDefOf.Sand`).
  4. If `preferRock && terrainDef.supportsRock` (full-fill rock edifice or `Caves[c] > 0`), forces `RockDefAt(c).building.naturalTerrain`.
- **1.7 water, beaches, and rivers (no `RiverMaker` in 1.7):**
  - Beaches, lakes, wetlands, and rivers live in `TileMutatorWorker` subclasses invoked by `GenStep_MutatorPostElevationFertility` and `GenStep_MutatorPostTerrain`:
    - `TileMutatorWorker_Coast`: uses `Find.World.CoastAngleAt(tile, BiomeDefOf.Ocean)` + `MapNoiseUtility.FalloffAtAngle` + two `AddDisplacementNoise` passes (`< 0.4f` `DeepOceanWaterTerrainAt`, `< 0.5f` `ShallowOceanWaterTerrainAt`, `< 0.6f` `BeachTerrainAt` if `ShouldGenerateBeachSand`).
    - `TileMutatorWorker_Lake` / `TileMutatorWorker_Wetland`: lake radial falloff (`DistFromPoint` + displacement) and wetland `RidgedMultifractal(0.03f, 2, 2)`.
    - `TileMutatorWorker_River` (replaces legacy `RiverMaker`): builds `map.waterInfo.riverGraph` (`List<RiverNode>`) from `SurfaceTile.Rivers` ordered by `riverDist`, computes `nodeDepthMaps` (`(map.Size.x + 50) * (map.Size.z + 50)`) via `GetDisplacedPoint` + `riverWidthNoise` + `shallowizer` (`Perlin` + `Abs`) + `riverbankNoise`, and sets `DeepMovingWaterTerrainAt` (`depth > 4f && shallowizer > 0.2f`), `ShallowMovingWaterTerrainAt` (`depth > 0f`), or `RiverbankTerrainAt`.
- **Roads (`RimWorld.GenStep_Roads` & `RoadDefGenStep*`):**
  - Reads `Find.WorldGrid.GetRoadDef(map.Tile, neighbor)` and `GetHeadingFromTo`, finds map-edge exits (`FindRoadExitCell`), runs `map.pathFinder.FindPathNow` across the map, converts nodes to cubic Beziers (`DrawCurveSegment`) into `DistanceElement[map.Size.x, map.Size.z]`, then evaluates `RoadDef.roadGenSteps` (`RoadDefGenStep_Bulldoze`, `RoadDefGenStep_DryWithFallback`, `RoadDefGenStep_Place` with `chancePerPositionCurve`).
- **Reuse vs. reimplement:**
  - Directly reusable per-cell: `TerrainThreshold.TerrainAtValue`, `BiomeDef.terrainsByFertility`, `BiomeDef.gravelTerrain`, `BiomeDef.coastalBeachTerrain` / `riverbankTerrain` / `water*Terrain` / `ocean*Terrain`.
  - Not reusable without modification: `TerrainPatchMaker` (caches per `Map` and calls `map.floodFiller` when `minSize > 0`), `TileMutatorWorker_Coast`/`River` and `GenStep_Roads` (all assume single-tile `map.Size` bounds, `map.pathFinder`, and `map.waterInfo.riverGraph`).

**Recommendation:** Reuse `BiomeDef.terrainsByFertility`, `TerrainThreshold.TerrainAtValue`, `BiomeDef` water/beach/gravel/riverbank fields, and `TerrainPatchMaker` noise parameters (without `map.floodFiller`). Reimplement coast falloff, river splines (`RiverDef.widthOnMap`), and road splines (`RoadDef` terrain steps) in global coordinates across tile boundaries.

---

## 4. `GenStep_RocksFromGrid`

- **Vanilla algorithm (`RimWorld.GenStep_RocksFromGrid`, `Verse.RockNoises`, `RimWorld.GenStep_ScatterLumpsMineable`):**
  - **Rock selection:** `RockNoises.Init(map)` creates one `Perlin(0.005f, 2.0, 0.5, 6, ...)` per `ThingDef` in `Find.World.NaturalRockTypesIn(map.Tile)`. `GenStep_RocksFromGrid.RockDefAt(c)` picks whichever rock noise has the maximum value at `c`.
  - **Mountains & roofs:** Skips if `map.TileInfo.WaterCovered`. For `elevation > 0.7f`: spawns `RockDefAt(c)` (unless `caves[c] > 0f`) and assigns roof:
    - `elevation > 0.7f * 1.14f` (`0.798f`) → `RoofDefOf.RoofRockThick`
    - `elevation > 0.7f * 1.04f` (`0.728f`) → `RoofDefOf.RoofRockThin`
    Then flood-fills contiguous natural roofs and strips any roof island `< 20` cells (`MinRoofedCellsPerGroup = 20`).
  - **Ore lumps:** Runs `GenStep_ScatterLumpsMineable` (`minSpacing = 5f`, `useNomadicMineables = true`) with `countPer10kCellsRange` from `GetResourceBlotchesPer10KCellsForMap(map)`: `Flat = 4f`, `SmallHills = 8f`, `LargeHills = 11f`, `Mountainous = 15f`, `Impassable = 16f`. Picks `ThingDef` weighted by `building.mineableScatterCommonality` and spawns `GridShapeMaker.IrregularLump` (`mineableScatterLumpSizeRange`) onto `building.isNaturalRock` cells.

**Recommendation:** Reuse the exact `0.005f` Perlin rock-type selection (seeded per rock def / world seed, sampling from `NaturalRockTypesIn(tile)`), roof thresholds (`0.798f` thick / `0.728f` thin, optionally trimming `< 20`-cell islands within the chunk), and `GetResourceBlotchesPer10KCellsForMap` densities with deterministic chunk-local ore lump placement (`GridShapeMaker.IrregularLump` clamped to the chunk).

---

## 5. Plants (`GenStep_Plants` / `WildPlantSpawner` / `BiomeDef`)

- **Fields & algorithm:**
  - `BiomeDef`: `plantDensity` (`float`), `wildPlants` (`List<BiomePlantRecord>` of `{ ThingDef plant; float commonality; }`), `wildPlantsCareAboutLocalFertility`, `wildPlantsAreCavePlants`, `wildPlantRegrowDays` (plus `ThingDef.plant.wildBiomes` merged in `BiomeDef.CachePlantCommonalitiesIfShould` and `WildPlantSpawner.CachePlantCommonalitiesIfShould`).
  - `GenStep_Plants` (`SeedPart = 578415222`) computes `CurrentPlantDensityFactor` (`map.TileInfo.PlantDensityFactor * gameConditionManager`) and `CurrentWholeMapNumDesiredPlants` (iterates `CellRect.WholeMap(map)`), then calls `map.wildPlantSpawner.CheckSpawnWildPlantAt(c, plantDensityFactor, wholeMapNumDesiredPlants, setRandomGrowth: true)` on `map.cellsInRandomOrder` (skipping `0.001f`).
  - `WildPlantSpawner.SpawnPlant(plant, map, cell, setRandomGrowth: true)` sets `Growth = Clamp01(InitialGrowthRandomRange.RandomInRange)` (`[0.15f, 1.5f]`) and random `Age`.
- **Can `WildPlantSpawner` be called for a sub-rect?** Not cleanly as-is:
  1. `WildPlantSpawner` caches `cachedPlantCommonalities` and `AllWildPlants` **once per `Map`** from `map.Biomes` (it cannot switch biomes per chunk across a multi-biome window).
  2. `CurrentWholeMapNumDesiredPlants` scans `CellRect.WholeMap(map)` (562,500 cells on 750²), and `SaturatedAt` / `PlantChoiceWeight` query whole-map counts (`map.listerThings.ThingsInGroup(ThingRequestGroup.NonStumpPlant).Count` and `map.Area`), so desert and forest chunks in the same window would skew each other.

**Recommendation:** Do not call `WildPlantSpawner.CheckSpawnWildPlantAt` directly. Reuse `BiomeDef.CommonalityOfPlant` / `wildPlants` (plus `ThingDef.plant.wildBiomes`), `Tile.PlantDensityFactor`, `BiomeDef.plantDensity`, local cell fertility, and `WildPlantSpawner.SpawnPlant` (or equivalent `ThingMaker.MakeThing` + `GenSpawn.Spawn`) scoped purely to the 50×50 chunk.

---

## 6. Animals (`WildAnimalSpawner` / `GenStep_Animals` / `BiomeDef`)

- **Fields & algorithm:**
  - `BiomeDef`: `animalDensity` (`float`), `wildAnimals` (`List<BiomeAnimalRecord>`), `pollutionWildAnimals`, `coastalWildAnimals`, `AllWildAnimals`, `CommonalityOfAnimal(PawnKindDef)`.
  - `GenStep_Animals` loops while `!map.wildAnimalSpawner.AnimalEcosystemFull`, calling `RCellFinder.RandomAnimalSpawnCell_MapGen(map)` and `map.wildAnimalSpawner.SpawnRandomWildAnimalAt(loc, canFlyIn: false)` (up to 10,000 iterations).
  - `WildAnimalSpawner.DesiredTotalAnimalWeight = map.Area / (10000f / DesiredAnimalDensity)`, where `DesiredAnimalDensity` scales `map.TileInfo.AnimalDensity` by the fraction of biome commonality seasonally acceptable (`map.mapTemperature.SeasonAcceptableFor(a.race)`) and `PollutionToAnimalDensityFactorCurve`. `CurrentTotalAnimalWeight` sums `kindDef.ecoSystemWeight` across all factionless `map.mapPawns.AllPawnsSpawned`.
  - `SpawnRandomWildAnimalAt` weights `BiomeDef.AllWildAnimals` by `CommonalityOfAnimalNow` (`CommonalityOfAnimal / wildGroupSize.Average`, plus pollution/coastal/mutator factors) and spawns `wildGroupSize.RandomInRange` pawns via `PawnGenerator.GeneratePawn(animalKind)` + `GenSpawn.Spawn`.
- **Sub-rect behavior:** `GenStep_Animals` / `AnimalEcosystemFull` operates against whole-map `map.Area` and `AllPawnsSpawned`, and `map.BiomeAt(loc)` only uses `map.MixedBiomeComp` (not arbitrary world tiles).

**Recommendation:** Reimplement per-chunk animal spawning: compute the chunk's eco-weight budget `(2500f / 10000f) * chunkTile.AnimalDensity * seasonalFactor` (carrying fractional remainder or rolling probabilistically so small 50×50 chunks still spawn herds), pick `PawnKindDef` using `chunkTile.PrimaryBiome.AllWildAnimals` and `CommonalityOfAnimal`, and spawn `wildGroupSize` pawns via `PawnGenerator.GeneratePawn` + `GenSpawn.Spawn` on walkable unroofed cells inside the chunk.

---

## 7. Making the Start Map with a Custom `MapGeneratorDef`

- **How start map size and generator are chosen:**
  - `Verse.Root_Play.SetupForQuickTestPlay()` sets `Find.GameInitData.mapSize = 250` (`GameInitData.DefaultMapSize = 250`); `RimWorld.Dialog_AdvancedGameConfig` exposes presets `200..325` (`350, 400` if `Prefs.TestMapSizes`). Neither `GameInitData`, `Game.InitNewGame()`, nor `MapGenerator.GenerateMap()` clamps `mapSize` to 400.
  - `Verse.Game.InitNewGame()` constructs `new IntVec3(initData.mapSize, 1, initData.mapSize)` and calls `MapGenerator.GenerateMap(intVec, settlement, initData.mapGeneratorDef ?? settlement.MapGeneratorDef, settlement.ExtraGenStepDefs)`.
  - `RimWorld.Planet.Settlement.MapGeneratorDef` falls back to `MapGeneratorDefOf.Base_Player` when `Faction == Faction.OfPlayer` (base `MapParent.MapGeneratorDef` falls back to `MapGeneratorDefOf.Encounter`).
- **Start spot & scenario arrival GenSteps:**
  - `RimWorld.GenStep_FindPlayerStartSpot`: if `!MapGenerator.PlayerStartSpotValid`, rebuilds regions/rooms, runs `FindLargestContiguousOpenArea(map)` (flood-fills `GetEdifice(map) == null` across the whole map — note vanilla has a capture bug using `cell` instead of `x` in the predicate), and sets `MapGenerator.PlayerStartSpot = CellFinderLoose.TryFindCentralCell(map, 7, 10, Validator)` checking `TerrainAffordanceDefOf.Heavy` and `!cell.Roofed(map)`.
  - `RimWorld.GenStep_ScenParts` calls `Find.Scenario.GenerateIntoMap(map)` → `ScenPart_PlayerPawnsArriveMethod.GenerateIntoMap(map)` (`DoDropPods` uses `DropPodUtility.DropThingGroupsNear(MapGenerator.PlayerStartSpot, map, ...)` or `DoGravship`).
  - `RimWorld.GenStep_Fog` sets all cells fogged, then flood-unfogs from `MapGenerator.PlayerStartSpot` and `MapGenerator.rootsToUnfog`.
- **Can a mod force a 750×750 start map?** Yes. Setting `Find.GameInitData.mapSize = 750` and `Find.GameInitData.mapGeneratorDef = MyStartMapGenDef` before `Game.InitNewGame()` (or patching `Game.InitNewGame` / `Settlement.MapGeneratorDef`) produces a 750×750 start map using our `MapGeneratorDef` with no engine cap.

**Recommendation:** Force `initData.mapSize = 750` and `initData.mapGeneratorDef` via a Harmony prefix on `Game.InitNewGame()`. In the custom `MapGeneratorDef`, include: (1) our chunk-window start `GenStep` (generates the 15×15 chunks and sets `MapGenerator.PlayerStartSpot` to a valid heavy-affordance unroofed cell in the center chunk so `GenStep_FindPlayerStartSpot` skips its whole-map scan), (2) `GenStep_FindPlayerStartSpot` as fallback, (3) `GenStep_ScenParts`, and (4) `GenStep_Fog`.
