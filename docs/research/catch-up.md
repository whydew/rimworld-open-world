# RimWorld 1.7 Catch-Up Math Research (Milestone 2)

Target assembly: `C:\Program Files (x86)\Steam\steamapps\common\RimWorld\Assembly-CSharp.dll` (RimWorld `1.7.5005`, Waylith / .NET 10).  
Context: [ChunkSnapshot](../../Source/ChunkStore.cs) saves `UnloadTick = Find.TickManager.TicksGame` on unload and restores via `GenSpawn.Spawn(..., respawningAfterLoad: true)` inside [Window.Recycle](../../Source/Window.cs), followed by `map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms()`. Elapsed ticks: `deltaTicks = Find.TickManager.TicksGame - snapshot.UnloadTick`.

---

## 1. Vanilla Unloaded-Map & Fast-Forward Primitives

Vanilla has **no** general-purpose "pass N ticks on an unloaded map" method. Unloaded site/settlement maps are either kept ticking or destroyed (`RimWorld.Planet.Site.ShouldRemoveMapNow`, `Settlement`), while off-map state uses a small set of specialized helpers:

- **Mothballed world pawns (`Verse.Pawn`, `RimWorld.Planet.WorldPawns`)**:
  - `WorldPawns.DoMothballProcessing()` (`private void DoMothballProcessing()`, every `15000` ticks) calls `tmpPawnsToTick[i].TickMothballed(15000)` (`public void TickMothballed(int interval)`).
  - `Pawn.TickMothballed(int interval)` runs only:
    - `ageTracker.AgeTickMothballed(interval)` (`public void AgeTickMothballed(int interval)`)
    - `records.RecordsTickMothballed(interval)` (`public void RecordsTickMothballed(int interval)`)
  - Vanilla explicitly **freezes** all `Need` instances on unspawned non-caravan pawns: `Need.IsFrozen` (`protected virtual bool IsFrozen`) returns `!IsPawnInteractableOrVisible`, where `IsPawnInteractableOrVisible` (`private bool`) is `false` unless `pawn.SpawnedOrAnyParentSpawned || pawn.IsCaravanMember() || PawnUtility.IsTravelingInTransportPodWorldObject(pawn)`.
- **Map-free temperature & seasonal lookup**:
  - `Verse.GenTemperature.GetTemperatureFromSeasonAtTile(int absTick, PlanetTile tile)` (`public static float`): `tile2.temperature + OffsetFromSeasonCycle(absTick, tile)` (no daily sun cycle or noise).
  - `Verse.GenTemperature.AverageTemperatureAtTileForTwelfth(PlanetTile tile, Twelfth twelfth)` (`public static float`): averages 120 samples across a 300,000-tick twelfth.
  - `RimWorld.Planet.TileTemperaturesComp` (accessible via `Find.World.tileTemperatures`):
    - `public float OutdoorTemperatureAt(PlanetTile tile, int absTick)` (seasonal + Perlin daily random variation + sun cycle).
    - `public float AverageTemperatureForTwelfth(PlanetTile tile, Twelfth twelfth)` (cached per twelfth).
  - `Verse.TickManager.TicksAbs` (`public int TicksAbs => ticksGameInt + gameStartAbsTick`) and `Verse.GenTicks.TicksAbs` (`public static int TicksAbs`).
  - `RimWorld.GenDate`: `TicksPerDay = 60000`, `TicksPerTwelfth = 300000`, `TicksPerYear = 3600000`, `DayPercent(long absTicks, float longitude)`.
- **Map-free plant growth benchmark (`Verse.MapPlantGrowthRateCalculator`)**:
  - `public float QuadrumGrowthRateFor(Quadrum quadrum, ThingDef plantDef, TerrainDef terrainDef)` and `private void SimulateGrowthRateForDay(int nowTicks, GrowthRateAccumulator growthRates)` sample `TileTemperaturesComp.OutdoorTemperatureAt` and `GenCelestial.CelestialSunGlow(PlanetTile tile, int ticksAbs)` 24 times/day across the year to precompute growth factors without a live map.

---

## 2. Per-System Findings (Members, Vanilla Logic, Pitfalls)

### 2.1 Plant Growth, Age, Death & Leafless (`RimWorld.Plant`, `RimWorld.PlantUtility`)

- **Verified members**:
  - `protected float growthInt = 0.15f;` / `public virtual float Growth { get; set; }` (clamped `0..1`, clears `cachedLabelMouseover`)
  - `protected int ageInt;` / `public virtual int Age { get; set; }`
  - `protected int unlitTicks;` (private/protected; no public property)
  - `protected int madeLeaflessTick = -99999;` (no public setter; `public bool LeaflessNow` checks `Find.TickManager.TicksGame - madeLeaflessTick < 60000`)
  - `protected virtual bool Resting` (`GenLocalDate.DayPercent(this) < 0.25f || > 0.8f`, i.e. 45% of day resting, 55% active)
  - `public virtual float GrowthRate` (`Blighted ? 0 : !PlantUtility.GrowthSeasonNow(Position, Map, def) ? 0 : GrowthRateFactor_Fertility * GrowthRateFactor_Temperature * GrowthRateFactor_Light * GrowthRateFactor_NoxiousHaze * GrowthRateFactor_Drought`)
  - `protected float GrowthPerTick` (`1f / (60000f * def.plant.growDays) * GrowthRate` when `LifeStage == PlantLifeStage.Growing && !Resting && !vacuum`)
  - `public virtual PlantLifeStage LifeStage` (`Sowing` `< 0.0001f`, `Mature` `> 0.999f`, else `Growing`)
  - `public float GrowthRateFactor_Fertility`, `GrowthRateFactor_Light`, `GrowthRateFactor_Temperature`
  - `RimWorld.PlantUtility`:
    - `public static bool GrowthSeasonNow(IntVec3 c, Map map, ThingDef plantDef)`
    - `public static float GrowthRateFactorFor_Fertility(ThingDef def, float fertilityAtCell)`
    - `public static float GrowthRateFactorFor_Light(ThingDef def, float glow)`
    - `public static float GrowthRateFactorFor_Temperature(ThingDef plant, float cellTemp)`
  - `public virtual float CurrentDyingDamagePerTick` (`0.005f` when `def.plant.LimitedLifespan && ageInt > def.plant.LifespanTicks`, or `unlitTicks > 450000`; returns `0f` if `!Spawned`)
  - `public bool Dying => CurrentDyingDamagePerTick > 0f;`
  - `protected virtual void CheckMakeLeafless()` / `public virtual void MakeLeafless(LeaflessCause cause, bool sendMessage = true)`
  - `public override void TickLong()` (runs every 2000 ticks: `CheckMakeLeafless()`, adds `GrowthPerTick * 2000f`, `ageInt += 2000`, applies `Mathf.CeilToInt(CurrentDyingDamagePerTick * 2000f)` rotting damage)
- **Vanilla per-tick approximation**:
  - `TickLong` advances `ageInt += 2000`, `growthInt += GrowthPerTick * 2000f` (only during active daylight 0.25..0.80 dayPercent and when temperature is within `(minGrowthTemperature, maxGrowthTemperature)`), and kills old plants (`ageInt > def.plant.LifespanTicks`) at `0.005` HP/tick (`300` HP/day).
- **Pitfalls**:
  - **Must not evaluate `Plant` rate/damage properties before spawn + room rebuild**: `GrowthRateFactor_Fertility` reads `Map.fertilityGrid` (NRE if unspawned), `GrowthRateFactor_Light` reads `Map.glowGrid` (NRE if unspawned), `GrowthRateFactor_Temperature` logs `"Got temperature for null map."`, `GrowthSeasonNow(c, map, def)` returns `false` if `c.GetRoomOrAdjacent(map, RegionType.Set_All) == null`, `CurrentDyingDamagePerTick` returns `0f` if `!Spawned`, and `MakeLeafless` calls `map.mapDrawer.MapMeshDirty(...)` (NRE if unspawned).
  - `SpawnSetup(Map map, bool respawningAfterLoad)` skips `CheckMakeLeafless()` when `respawningAfterLoad == true` (which `ChunkSnapshot.Restore` passes!). Calling `CheckMakeLeafless()` (or `TickLong()` once) after `TryRebuildDirtyRegionsAndRooms()` handles cold/pollution leaflessness cleanly.
  - Because a plant unloaded at night has `Resting == true` and `GroundGlowAt == 0`, reading `plant.GrowthRate` at restore time would be `0` if restored at night. Use an integrated or representative daytime/seasonal factor instead of instantaneous `GrowthRate`.
  - If `ageInt + deltaTicks > def.plant.LifespanTicks` and `def.plant.LimitedLifespan` (not trees: `lifespanDaysPerGrowDays > 0f`), plants die within `< 1` day of crossing lifespan (`0.005 * 60000 = 300` HP/day); also `Plant.Destroy` / `Kill` must run post-spawn (or be omitted from spawn pre-spawn, except `WildPlantSpawner` won't immediately regrow cleared grass unless ticked).

### 2.2 Item & Corpse Rot (`RimWorld.CompRottable`, `Verse.GenTemperature`)

- **Verified members**:
  - `public float RotProgress { get; set; }` (setter checks `if (stage != Stage) StageChanged()`, which for `parent is Corpse corpse` calls `corpse.RotStageChanged()`)
  - `public float RotProgressPct => RotProgress / (float)PropsRot.TicksToRotStart;`
  - `public RotStage Stage` (`Fresh` `< TicksToRotStart`, `Rotting` `< TicksToDessicated`, `Dessicated` `>= TicksToDessicated`)
  - `public bool Active` (checks `PropsRot.disableIfHatcher` + `!disabled`)
  - `public CompProperties_Rottable PropsRot` (`daysToRotStart`, `rotDestroys`, `rotDamagePerDay = 40f`, `daysToDessicated = 999f`, `dessicatedDamagePerDay`)
  - `public void RotImmediately(RotStage stage = RotStage.Rotting)`
  - `public int ApproxTicksUntilRotWhenAtTempOfTile(PlanetTile tile, int ticksAbs)`
  - `public static float GenTemperature.RotRateAtTemperature(float temperature)` (`<= 0°C -> 0`, `>= 10°C -> 1`, linear `temp / 10f` in `(0, 10)`)
- **Vanilla per-tick approximation**:
  - `CompRottable.TickInterval(int delta)` adds `GenTemperature.RotRateAtTemperature(parent.AmbientTemperature) * delta` to `RotProgress`.
  - If `Stage == RotStage.Rotting && PropsRot.rotDestroys`, calls `parent.Destroy()` (most food items have `rotDestroys = true`).
  - Otherwise, each `60000f` boundary crossed in `RotProgress` applies `PropsRot.rotDamagePerDay` (default `40` HP/day) while `Rotting`, or `PropsRot.dessicatedDamagePerDay` while `Dessicated` (unless `ParentHolder` prevents deterioration inside, e.g. graves/caskets).
- **Pitfalls**:
  - **`parent.AmbientTemperature` is wrong pre-spawn**: `Thing.AmbientTemperature` checks `Spawned` -> `ParentHolder` -> `SpawnedOrAnyParentSpawned` -> `Tile.Valid` -> returns `21f`. Unspawned `Thing.Tile` returns `PlanetTile.Invalid`, so `parent.AmbientTemperature` **always returns `21f`** before `GenSpawn.Spawn`!
  - Even post-spawn, `GenTemperature.GetTemperatureForCell(Position, Map)` requires `Room` to exist (`TryRebuildDirtyRegionsAndRooms()` must finish first) — AND indoor freezers have unpowered coolers while unloaded (see §2.9).
  - Pre-spawn `Corpse.RotStageChanged()` calls `InnerPawn.Drawer.renderer.SetAllGraphicsDirty()`, `WoundOverlays.ClearCache()`, and `NotifyColonistBar()`, which is safe if `InnerPawn.Drawer` exists, or safer post-spawn.
  - Pre-spawn `parent.Destroy()` skips `Messages.Message` and `GasUtility.AddGas` (both guard on `parent.Spawned` / `parent.SpawnedOrAnyParentSpawned`), which is actually desirable for catch-up so players aren't spammed on chunk load.

### 2.3 Item Deterioration Outdoors (`RimWorld.SteadyEnvironmentEffects`, `RimWorld.StatPart_EnvironmentalEffects`)

- **Verified members**:
  - `public void SteadyEnvironmentEffectsTick()` (checks `Mathf.CeilToInt(map.Area * 0.0006f)` random cells/tick; each cell visited `0.0006 * 60000 = 36` times/day)
  - `public static float FinalDeteriorationRate(Thing t, List<string> reasons = null)`
  - `public static float FinalDeteriorationRate(Thing t, bool roofed, bool roomUsesOutdoorTemperature, TerrainDef terrain, List<string> reasons = null)`
  - `public static bool ProtectedByEdifice(IntVec3 c, Map map)`
  - `public static void DoDeteriorationDamage(Thing t, IntVec3 pos, Map map, bool sendMessage)`
  - `Verse.Thing`: `public virtual int HitPoints { get; set; }`, `public int MaxHitPoints`, `public DamageWorker.DamageResult TakeDamage(DamageInfo dinfo)`, `public virtual void Destroy(DestroyMode mode = DestroyMode.Vanish)`
- **Vanilla per-tick approximation**:
  - `TryDoDeteriorate` calls `Rand.Chance(num / 36f)` per visit (`~36` visits/day) to deal `1` HP of `DamageDefOf.Deterioration`, so expected damage is `FinalDeteriorationRate(t) / 60000f` HP/tick (note: also recurses onto `corpse.InnerPawn.apparel.WornApparel`).
- **Pitfalls**:
  - `StatPart_EnvironmentalEffects.ActiveFor(Thing t)` requires `t.Spawned` (`return t != null && t.Spawned && t.def.deteriorateFromEnvironmentalEffects`), and `FinalDeteriorationRate(Thing t)` returns an incorrect `0` or unroofed-only rate if `!t.Spawned` or before `room` is rebuilt (`room?.UsesOutdoorTemperature ?? false` is `false` when `room == null`!).
  - Must run **after** `GenSpawn.Spawn` **and** `map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms()`.
  - `FinalDeteriorationRate` depends on instantaneous `map.weatherManager.RainRate` (`Mathf.Lerp(1f, 5f, RainRate)` in `StatPart_EnvironmentalEffects.TransformValue`); multiplying a rainy snapshot's rate over days of catch-up would overestimate deterioration by up to 5x.
  - `Thing.TakeDamage` is safe when spawned (`HitPoints` setter or `TakeDamage(DamageInfo)` handles `Kill()` cleanly); avoid `DoDeteriorationDamage` with `sendMessage: true` to prevent storage-lost message spam.

### 2.4 Wild Animal Hunger, Age & Pregnancy (`Verse.Pawn`, `Verse.Pawn_AgeTracker`, `RimWorld.Need_Food`, `Verse.Hediff_Pregnant`)

- **Verified members**:
  - `Verse.Pawn`: `public void TickMothballed(int interval)` (calls `ageTracker.AgeTickMothballed(interval)` and `records.RecordsTickMothballed(interval)`)
  - `Verse.Pawn_AgeTracker`:
    - `public void AgeTickMothballed(int interval)`
    - `public float BiologicalTicksPerTick` (`1f` for non-humanlike animals)
    - `public long AgeBiologicalTicks { get; set; }` (`get` returns `ageBiologicalTicksInt`)
    - `public float Growth => growth;`
    - `private void TickBiologicalAge(int interval)`, `private void CalculateGrowth(int interval)`, `private void BirthdayBiological(int birthdayAge)`
  - `RimWorld.Pawn_NeedsTracker`: `public Need_Food food;`, `public void NeedsTrackerTickInterval(int delta)`
  - `RimWorld.Need_Food`:
    - `public float FoodFallPerTick`
    - `public float FoodFallPerTickAssumingCategory(HungerCategory hunger, bool ignoreMalnutrition = false)`
    - `public override void NeedInterval()` (runs every 150 ticks: `CurLevel -= FoodFallPerTick * 150f`; adjusts `HediffDefOf.Malnutrition` by `±0.0011325f` when `Starving`)
    - `public int lastNonStarvingTick = -99999;`
  - `Verse.Hediff_Pregnant`:
    - `public float GestationProgress { get; private set; }` (backed by `Hediff.Severity`)
    - `public override void TickInterval(int delta)`: `GestationProgress += PawnUtility.BodyResourceGrowthSpeed(pawn) / (pawn.RaceProps.gestationPeriodDays * 60000f) * delta;` at `>= 1f` calls `DoBirthSpawn(pawn, Father)` and `pawn.health.RemoveHediff(this)`.
  - `RimWorld.PawnUtility`: `public static float BodyResourceGrowthSpeed(Pawn pawn)` (`pawn.needs?.food?.CurCategory.HungerMultiplier() ?? 1f`)
- **Pitfalls**:
  - **Hunger without grazing kills all unloaded wildlife**: Wild animals cannot run `JobGiver_GetFood` (grazing/hunting) while despawned. Subtracting `FoodFallPerTick * deltaTicks` without simulating food intake will starve every wild animal to death after ~2–3 days away. Also `Need.IsFrozen` is `true` whenever despawned, so calling `NeedInterval()` directly before spawn is a no-op!
  - **`AgeTickMothballed(deltaTicks)` works cleanly, with minor caveats**: `CalculateGrowth(interval)` calls `RecalculateLifeStageIndex()` -> `pawn.Drawer.renderer.SetAllGraphicsDirty()`, and `BirthdayBiological(i)` can add age hediffs or trigger `ChoiceLetter`s for humanlikes (`PawnUtility.ShouldSendNotificationAbout(pawn)`). Calling `AgeTickMothballed` only on non-humanlikes (or after spawn) avoids letter spam; if `lifeStageChange` is set pre-spawn, `AgeTickInterval` calls `PostResolveLifeStageChange()` (`health.CheckForStateChange`) on the first live tick.
  - **`Hediff_Pregnant.DoBirthSpawn` requires spawned mother or WorldPawn**: `PawnUtility.TrySpawnHatchedOrBornPawn` only spawns on a map if `motherOrEgg.SpawnedOrAnyParentSpawned`; otherwise it checks `IsCaravanMember()`, `ParentHolder`, or `IsWorldPawn()`. Calling `DoBirthSpawn` on a despawned chunk pawn leaves newborns without a map and logs/fails unless done post-spawn (or capped at `0.99f` pre-spawn so birth triggers naturally on the first tick!).

### 2.5 Fuel Burn (`RimWorld.CompRefuelable`)

- **Verified members**:
  - `private float fuel;` / `public float Fuel => fuel;`
  - `public CompProperties_Refuelable Props` (`fuelConsumptionRate`, `fuelCapacity`, `consumeFuelOnlyWhenUsed`, `consumeFuelOnlyWhenPowered`, `externalTicking`, `destroyOnNoFuel`, `fuelConsumptionPerTickInRain`)
  - `private float ConsumptionRatePerTick => Props.fuelConsumptionRate / 60000f;`
  - `public void ConsumeFuel(float amount)` (subtracts `amount`; if `<= 0f`, clamps to `0f` and calls `Notify_RanOutOfFuel()`)
  - `private void Notify_RanOutOfFuel()` (`if (Props.destroyOnNoFuel) parent.Destroy(); parent.BroadcastCompSignal("RanOutOfFuel");`)
  - `public void Refuel(float amount)`
- **Vanilla per-tick approximation**:
  - `CompTick()` consumes `Props.fuelConsumptionRate / 60000f` per tick whenever `!Props.consumeFuelOnlyWhenUsed && (flickComp == null || flickComp.SwitchIsOn) && (!Props.consumeFuelOnlyWhenPowered || compPower.PowerOn) && !Props.externalTicking`.
- **Pitfalls**:
  - **Calling `ConsumeFuel` on an unspawned `Thing` NREs**: when fuel reaches `0f`, `Notify_RanOutOfFuel()` calls `parent.BroadcastCompSignal("RanOutOfFuel")`. `CompGlower.ReceiveCompSignal("RanOutOfFuel")` calls `UpdateLit(parent.Map)`, which dereferences `parent.Map.mapDrawer` and `parent.Map.glowGrid` -> **NullReferenceException if `!parent.Spawned`**!
  - `CompRefuelable.flickComp` is populated in `PostSpawnSetup`, so it is `null` before spawn. Run fuel catch-up **post-spawn** (or check `parent.GetComp<CompFlickable>()?.SwitchIsOn ?? true` and mutate `fuel` via field ref before `GenSpawn.Spawn` so `PostSpawnSetup` syncs `CompGlower.UpdateLit(parent.Map)`).
  - Buildings with `consumeFuelOnlyWhenPowered == true` (e.g. fueled stove/smith?) or `consumeFuelOnlyWhenUsed == true` (turrets, biosculpters) should not burn passive fuel.

### 2.6 Battery Drain (`RimWorld.CompPowerBattery`, `RimWorld.CompPower`)

- **Verified members**:
  - `private float storedEnergy;` / `public float StoredEnergy => storedEnergy;` / `public float StoredEnergyPct => storedEnergy / Props.storedEnergyMax;`
  - `private const float SelfDischargingWatts = 5f;`
  - `public static readonly float CompPower.WattsToWattDaysPerTick = 1.6666667E-05f;` (`1f / 60000f`)
  - `public void DrawPower(float amount)` (subtracts `amount`; logs `Log.Error` if `storedEnergy < 0f`)
  - `public void SetStoredEnergyPct(float pct)`
- **Vanilla per-tick approximation**:
  - `CompPowerBattery.CompTick()` runs `DrawPower(Mathf.Min(5f * CompPower.WattsToWattDaysPerTick, storedEnergy))` (`5` Wd per `60000`-tick day).
- **Pitfalls**:
  - `DrawPower` logs an error if `amount > storedEnergy`; always clamp `Mathf.Min(drain, battery.StoredEnergy)`.
  - `DrawPower` touches neither `Map` nor `PowerNet`, so it is completely safe pre-spawn or post-spawn.
  - Self-discharge alone ignores attached generators (solar/wind/geothermal) and consumers; if a player leaves a wind-powered freezer unloaded, self-discharge still drains batteries (realistic enough for isolated/unloaded grids in v1, or only accurate for disconnected batteries).

### 2.7 Snow Melt / Accumulation (`Verse.SnowGrid`, `RimWorld.SteadyEnvironmentEffects`)

- **Verified members**:
  - `Verse.SnowGrid`: `public float GetDepth(IntVec3 c)`, `public void SetDepth(IntVec3 c, float newDepth)` (clamps `0..1`, enforces `CanHaveSnow`), `public void AddDepth(IntVec3 c, float depthToAdd)`
  - `RimWorld.SteadyEnvironmentEffects`:
    - `private const float SnowMeltRateFactor = 0.0058f;`
    - `private const float SnowFallRateFactor = 0.046f;`
    - `private float MeltAmountAt(float temperature)` (`< 0 -> 0`; `< 10 -> temp * temp * 0.0058f * 0.1f`; `>= 10 -> temp * 0.0058f` per `SteadyEnvironmentEffects` cell visit, at `36` visits/day)
- **Pitfalls**:
  - `SteadyEnvironmentEffects` only melts unroofed or `room.UsesOutdoorTemperature` cells at `OutdoorTemp`, and indoor cells at `room.Temperature > 0f`.
  - Snow accumulation requires a weather history (`WeatherManager.SnowRate`) that does not exist for unloaded chunks. Guessing weather-driven accumulation is non-deterministic and error-prone; only melting (e.g. clearing outdoor snow when seasonal temperature is warm) is well-defined.
  - `ChunkSnapshot.RestoreGrids` already restores exact snow depth via `map.snowGrid.SetDepth(c, ...)` (and calls `RestoreGrids` twice around `GenSpawn.Spawn` because `SpawnSetup` clears snow under edifices).

### 2.8 Filth & Corpse Decay (`RimWorld.Filth`, `Verse.Corpse`)

- **Verified members**:
  - `RimWorld.Filth`:
    - `private int growTick;` / `public int TicksSinceThickened => Find.TickManager.TicksGame - growTick;`
    - `private int disappearAfterTicks;` / `public int DisappearAfterTicks => disappearAfterTicks;`
    - `public void ThinFilth()`
  - `Verse.Corpse`:
    - `public int timeOfDeath = -1;` / `public int Age { get; set; }` (`Find.TickManager.TicksGame - timeOfDeath`)
    - `private int vanishAfterTimestamp = -1;`
    - `private bool ShouldVanish` (`InnerPawn.RaceProps.Animal && vanishAfterTimestamp > 0 && Age >= vanishAfterTimestamp && Spawned && this.GetRoom() != null && this.GetRoom().TouchesMapEdge && !Map.roofGrid.Roofed(Position)`)
    - `Corpse` is a `ThingWithComps` carrying `CompRottable` (with `CompProperties_Rottable.dessicatedDamagePerDay > 0`, so desiccated corpses crumble via `CompRottable` damage).
- **Vanilla per-tick approximation & pitfalls**:
  - **`Filth` already stores `growTick` as an absolute `TicksGame` timestamp.** Elapsed time is automatically accounted for when `TicksGame` advances! `SteadyEnvironmentEffects.DoCellSteadyEffects` destroys filth once `filth.DisappearAfterTicks != 0 && filth.TicksSinceThickened > filth.DisappearAfterTicks`. (Rain-washing requires weather history.)
  - **`Corpse` already stores `timeOfDeath` as a `TicksGame` timestamp**, and its rot/desiccation/crumbling is handled entirely by `CompRottable` (§2.2). Note: `Corpse.ShouldVanish` requires `Spawned` and `Room.TouchesMapEdge` and `!Roofed` (not available pre-spawn).

### 2.9 Temperature Reset (`Verse.MapTemperature`, `Verse.RoomTempTracker`, `Verse.TemperatureVacuumCache`, `Verse.RegionAndRoomUpdater`)

- **Verified members**:
  - `Verse.MapTemperature`: `public float OutdoorTemp { get; }` (reads `Find.World.tileTemperatures.GetOutdoorTemp(map.Tile)`), `public float SeasonalTemp { get; }`
  - `Verse.RoomTempTracker`:
    - `public RoomTempTracker(Room room, Map map)` (initializes `Temperature = map.mapTemperature.OutdoorTemp`)
    - `public float Temperature { get; set; }` (clamped `-273.15f..1000f`)
    - `public void EqualizeTemperature()`
  - `Verse.TemperatureVacuumCache`:
    - `public void ResetCachedCellInfo(IntVec3 c)`
    - `public bool TryGetAverageCachedRoomTempVacuum(Room r, out float temperature, out float vacuum)`
  - `Verse.RegionAndRoomUpdater`:
    - `NotifyAffectedDistrictsAndRoomsAndUpdateTemperatureVacuum()` reads `map.TemperatureVacuumCache.TryGetAverageCachedRoomTempVacuum(room, ...)` when creating `newRooms`, before `map.regionDirtyer.SetAllClean()` clears `tempCache`.
- **Pitfalls (critical Open World bug/hazard)**:
  - **Slot recycling leaves stale `TemperatureVacuumCache` data**: In [ChunkStore.cs](../../Source/ChunkStore.cs), `ChunkSnapshot.ClearCell` does **not** call `map.TemperatureVacuumCache.ResetCachedCellInfo(c)`, and `Unload` despawns buildings which triggers `RegionDirtyer.Notify_WalkabilityChanged` -> `map.TemperatureVacuumCache.TryCacheRegionTempInfo(c, reg)`. When a new chunk is restored into that slot and `TryRebuildDirtyRegionsAndRooms()` runs, `newRooms` can inherit the **previous chunk's** cached room temperature instead of resetting to outdoor temperature!
  - **Multi-tile map temperature mismatch**: `RoomTempTracker` initializes `Temperature` to `map.mapTemperature.OutdoorTemp` (which uses `map.Tile`, the window's anchor tile, not necessarily the chunk's `GlobalGrid.TileAtChunk(cx, cz)`). After a long absence (or with unpowered coolers/heaters), enclosed rooms in an unloaded chunk should reset to the chunk's current outdoor temperature `Find.World.tileTemperatures.GetOutdoorTemp(chunkTile)` (or `map.mapTemperature.OutdoorTemp` if same climate) so freezers don't stay magically at `-20°C` across summers without power, and ovens don't stay at `200°C`.

---

## 3. Recommended Minimal v1 Set (YAGNI)

All catch-up math should be deterministic, O(things) / O(cells) with zero per-tick loops, and split cleanly into **pre-spawn** (before `GenSpawn.Spawn`) and **post-rebuild** (after `map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms()`, so `Room`, `RoofGrid`, `GlowGrid`, and `FertilityGrid` are valid).

For time integration across multi-day absences, sample `GenTemperature.GetTemperatureFromSeasonAtTile(ticksAbs, chunkTile)` (or `Find.World.tileTemperatures.AverageTemperatureForTwelfth`) at **at most 4–12 evenly spaced points** (e.g. `steps = Mathf.Clamp(deltaTicks / 60000, 1, 12)`), using `chunkTile = new PlanetTile(GlobalGrid.Current.TileAtChunk(cx, cz))`.

### Include in v1 (6 items)

1. **Temperature reset (post-unload / post-rebuild)**:
   Clear `map.TemperatureVacuumCache.ResetCachedCellInfo(c)` for all cells of recycled slots during `ChunkSnapshot.ClearCell` (or before `TryRebuildDirtyRegionsAndRooms()`), so newly formed `Room`s never inherit a previous chunk's cached room temperature. After `TryRebuildDirtyRegionsAndRooms()`, for any newly restored non-outdoor room (`!room.UsesOutdoorTemperature`), reset `room.Temperature` toward `Find.World.tileTemperatures.GetOutdoorTemp(chunkTile)` — e.g. exponentially blended by `1f - Mathf.Exp(-deltaTicks / 30000f)` (effectively full reset after ~1 day, preserving short 1–2 hour round-trips).

2. **Item & corpse rot (`CompRottable`, pre-spawn)**:
   Before `GenSpawn.Spawn`, for each `ThingWithComps` with `CompRottable` (`comp.Active`), compute the mean `GenTemperature.RotRateAtTemperature(GenTemperature.GetTemperatureFromSeasonAtTile(sampleTick, chunkTile))` over `steps` samples from `UnloadTick` to `now`, multiply by `deltaTicks`, and add to `comp.RotProgress` (using the `RotProgress` property setter so `StageChanged()` runs if needed). If `comp.Stage == RotStage.Rotting && comp.PropsRot.rotDestroys`, destroy/drop the thing from `Things` before spawning; otherwise if `comp.Stage != RotStage.Fresh`, apply `Mathf.FloorToInt(newRotProgress / 60000f) - Mathf.FloorToInt(oldRotProgress / 60000f)` days of `rotDamagePerDay` / `dessicatedDamagePerDay` to `HitPoints` (destroying/omitting if `<= 0`, respecting `ShouldTakeRotDamage()`).

3. **Plant growth, lifespan & leafless (post-rebuild)**:
   After `TryRebuildDirtyRegionsAndRooms()`, for each spawned `Plant` (ignoring `LifeStage == PlantLifeStage.Sowing`), add `deltaTicks` to `plant.Age`. Compute the fraction of `steps` samples where `GenTemperature.GetTemperatureFromSeasonAtTile(sampleTick, chunkTile)` is inside `(def.plant.minGrowthTemperature, def.plant.maxGrowthTemperature)` and multiply by the average `PlantUtility.GrowthRateFactorFor_Temperature(def, temp)` across those samples, by `plant.GrowthRateFactor_Fertility`, by `0.55f` (the vanilla non-`Resting` fraction of the day: `0.25..0.80`), and by `1f / (60000f * def.plant.growDays)` (skipping `GrowthRateFactor_Light` if `Resting`, or using `1f` outdoors / `plant.GrowthRateFactor_Light` for sunlamp-lit indoor crops) to advance `plant.Growth += deltaGrowth` (if `!plant.Blighted` and `LifeStage == PlantLifeStage.Growing`). Then call `CheckMakeLeafless()` (via reflection/Harmony, or check `AmbientTemperature < LeaflessTemperatureThresh`) and if `def.plant.LimitedLifespan && plant.Age > def.plant.LifespanTicks` by `>= 2000` ticks, destroy the expired plant.

4. **Item deterioration outdoors (post-rebuild)**:
   After `TryRebuildDirtyRegionsAndRooms()`, for each spawned `Thing` where `t.def.CanEverDeteriorate` (and `t.def.deteriorateFromEnvironmentalEffects`), compute `float rate = SteadyEnvironmentEffects.FinalDeteriorationRate(t)` using the current non-rain baseline (divide out `Mathf.Lerp(1f, 5f, map.weatherManager.RainRate)` if `!t.Position.Roofed(map)` so a single rainstorm at restore time doesn't multiply weeks of catch-up by 5x). Apply `int dmg = Mathf.FloorToInt(rate * (deltaTicks / 60000f))` via `t.TakeDamage(new DamageInfo(DamageDefOf.Deterioration, dmg))` (plus `corpse.InnerPawn.apparel.WornApparel` if `t is Corpse`), skipping if `dmg <= 0` so short unloads don't round down unfairly or cause spurious jitter.

5. **Fuel burn (`CompRefuelable`, post-spawn)**:
   After `GenSpawn.Spawn` (so `flickComp` is resolved and `CompGlower` handles `"RanOutOfFuel"` cleanly without NREs), for each `ThingWithComps` with `CompRefuelable comp` where `!comp.Props.consumeFuelOnlyWhenUsed && !comp.Props.consumeFuelOnlyWhenPowered && !comp.Props.externalTicking && (flickComp == null || flickComp.SwitchIsOn)`: call `comp.ConsumeFuel(Mathf.Min(comp.Fuel, comp.Props.fuelConsumptionRate / 60000f * deltaTicks))`. Note: do not use `Props.fuelConsumptionPerTickInRain` over long absences, since rain state is unknown while unloaded.

6. **Battery self-discharge (`CompPowerBattery`, pre-spawn)**:
   For each `ThingWithComps` with `CompPowerBattery comp` where `comp.StoredEnergy > 0f`, call `comp.DrawPower(Mathf.Min(comp.StoredEnergy, 5f * CompPower.WattsToWattDaysPerTick * deltaTicks))`. This matches vanilla's exact `5 W` (`5 Wd/day`) self-discharge and is safe pre-spawn.

---

### Skip in v1 (and Why)

- **Wild animal hunger / malnutrition (`Need_Food`)**:
  Vanilla freezes all needs (`Need.IsFrozen == true`) on unspawned non-caravan pawns (`Pawn.TickMothballed` skips `needs`). Wild animals have no grazing/hunting simulation while unloaded, so draining `Need_Food` without fake foraging would kill every unloaded wild animal after ~2–3 days.
- **Wild animal aging & pregnancy (`Pawn_AgeTracker.AgeTickMothballed`, `Hediff_Pregnant`)**:
  Skipping in v1 (or deferring to Milestone 5 wildlife turnover): animals don't die of old age cleanly without health ticking, `BirthdayBiological` can emit letters/hediffs, and `Hediff_Pregnant` births need spawned-map handling or litter spawning on chunk arrival — low gameplay payoff relative to risk for wild fauna. (Easy to add later via `pawn.ageTracker.AgeTickMothballed(deltaTicks)` if desired.)
- **Snow accumulation (`SnowGrid` / `WeatherManager`)**:
  Unloaded chunks have no weather simulation (`WeatherManager.SnowRate`), so snow accumulation cannot be computed deterministically. (Optional tiny extension: melt existing outdoor snow if `meanTemp > 0` using `MeltAmountAt(meanTemp) * 36 * days`, or skip in v1 since snow already persists accurately across snapshots.)
- **Filth decay (`Filth`) & Corpse decay (`Corpse`)**:
  *Zero extra catch-up code needed*: `Filth.growTick` and `Corpse.timeOfDeath` are already `TicksGame` timestamps, so `Filth.TicksSinceThickened` and `Corpse.Age` automatically include `deltaTicks` once reloaded, and `Corpse` rot/crumbling is already covered by `CompRottable` (#2 above). At most, pre-spawn cull `Filth` where `DisappearAfterTicks != 0 && TicksSinceThickened > DisappearAfterTicks` as a pure spawn optimization.
- **Power grid net generation/consumption**:
  Simulating solar/wind/generators vs. consumers on unloaded chunks (which can span chunk boundaries into active windows) requires full `PowerNet` + weather + light history. Battery self-discharge (#6) is the right v1 scope.
