using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    public static partial class CatchUp
    {
        public static bool Enabled = true;
        internal static bool LastChangedVisuals { get; private set; }
        static readonly Action<Plant> checkMakeLeafless = AccessTools.MethodDelegate<Action<Plant>>(AccessTools.Method(typeof(Plant), "CheckMakeLeafless"));

        internal static int SampleSpan(int elapsed) => Math.Min(elapsed, GenDate.TicksPerYear);
        internal static int SampleCount(int span) => Mathf.Clamp(span / 60000, 1, 24);
        internal static int SampleOffset(int span, int samples, int i) => samples == 1 ? span / 2 : (int)((long)span * i / (samples - 1));
        internal static float RoomTempAfterGap(float roomTemp, float outdoorTemp, int elapsed)
            => Mathf.Lerp(roomTemp, outdoorTemp, 1f - (float)Math.Exp(-elapsed / 30000.0));
        internal static int PlantLifespanDamage(int elapsed, int age, int lifespanTicks, bool limitedLifespan)
        {
            int overshoot = limitedLifespan ? Math.Min(elapsed, age - lifespanTicks) : 0;
            return overshoot > 0 ? Mathf.CeilToInt(overshoot * .005f) : 0;
        }
        internal static float RotDamage(float before, float after, float ticksToStart, float ticksToDessicated, float rotDamagePerDay, float dessicatedDamagePerDay)
        {
            static int Days(float lo, float hi) => Math.Max(0, Mathf.FloorToInt(hi / 60000f) - Mathf.FloorToInt(lo / 60000f));
            return Days(Math.Max(before, ticksToStart), Math.Min(after, ticksToDessicated)) * rotDamagePerDay
                + Days(Math.Max(before, ticksToDessicated), after) * dessicatedDamagePerDay;
        }
        public static void Apply(Map map, ChunkSnapshot snapshot, int elapsed)
        {
            LastChangedVisuals = false;
            if (!Enabled || elapsed <= 0) return;
            Rand.PushState(Gen.HashCombineInt(Gen.HashCombineInt(snapshot.X, snapshot.Z), snapshot.UnloadTick));
            try { ApplySeeded(map, snapshot, elapsed); }
            finally { Rand.PopState(); }
        }

        static void ApplySeeded(Map map, ChunkSnapshot snapshot, int elapsed)
        {
            var timer = Stopwatch.StartNew();
            int tile = GlobalGrid.Current.TileAtChunk(snapshot.X, snapshot.Z);
            // A gap of a year or more samples one whole year (the annual mean); shorter gaps sample the gap itself.
            // Sampling a multi-year gap directly could land every sample in the same season.
            int span = SampleSpan(elapsed);
            int samples = SampleCount(span);
            var temperatures = new float[samples];
            var snowRates = new float[samples];
            float meanTemp = 0, meanRot = 0, meanRain = 0, meanSun = 0;
            for (int i = 0; i < samples; i++)
            {
                // Include both endpoints; a one-sample gap uses its midpoint.
                int offset = SampleOffset(span, samples, i);
                float temp = GenTemperature.GetTemperatureFromSeasonAtTile(snapshot.UnloadTick + offset + Find.TickManager.gameStartAbsTick, tile);
                temperatures[i] = temp; meanTemp += temp / samples;
                meanRot += GenTemperature.RotRateAtTemperature(temp) / samples;
                int tick = snapshot.UnloadTick + offset + Find.TickManager.gameStartAbsTick;
                var weather = ExpectedWeather(tile, temp, GenDate.DaysPassedSinceSettle - (Find.TickManager.TicksGame - snapshot.UnloadTick - offset) / 60000f);
                snowRates[i] = weather.snow; meanRain += weather.rain / samples;
                for (int hour = 0; hour < 24; hour++) meanSun += GenCelestial.CelestialSunGlow(tile, tick - tick % 60000 + hour * 2500) / (24 * samples);
                if (SelfTest.Enabled && SelfTest.Mode == "catchup") SelfTest.Info($"catchup: weather chunk=({snapshot.X},{snapshot.Z}) sample={i} temp={temp:F3} rain={weather.rain:F4} snow={weather.snow:F4}");
            }
            float outdoor = GenTemperature.GetTemperatureFromSeasonAtTile(Find.TickManager.TicksAbs, tile);
            var cellSet = new HashSet<IntVec3>(snapshot.Cells);
            var poweredCoolers = ApplyPower(map, snapshot, cellSet, elapsed, meanSun);
            var refrigerated = new Dictionary<Room, float>();
            var refrigeratedRotRates = new Dictionary<Room, float>();
            if (poweredCoolers != null)
                foreach (var cooler in poweredCoolers)
                {
                    var cold = cooler.Position + IntVec3.South.RotatedBy(cooler.Rotation);
                    var hot = cooler.Position + IntVec3.North.RotatedBy(cooler.Rotation);
                    if (!cold.InBounds(map) || !hot.InBounds(map) || cold.Impassable(map) || hot.Impassable(map)) continue;
                    var room = cold.GetRoom(map);
                    if (room == null || room.UsesOutdoorTemperature || hot.GetRoom(map) == room || !room.Cells.All(cellSet.Contains)) continue;
                    float target = cooler.GetComp<CompTempControl>().TargetTemperature;
                    refrigerated[room] = refrigerated.TryGetValue(room, out float existing) ? Math.Min(existing, target) : target;
                }
            // Only rooms wholly inside this chunk: a room reaching into loaded chunks kept running (coolers, heaters).
            var rooms = new HashSet<Room>();
            foreach (var c in snapshot.Cells)
            {
                var room = c.GetRoom(map);
                if (room != null && rooms.Add(room) && !room.UsesOutdoorTemperature && room.Cells.All(cellSet.Contains))
                {
                    float drifted = RoomTempAfterGap(room.Temperature, outdoor, elapsed);
                    if (refrigerated.TryGetValue(room, out float target))
                    {
                        room.Temperature = Math.Min(drifted, target);
                        refrigeratedRotRates[room] = temperatures.Average(temp => GenTemperature.RotRateAtTemperature(Math.Min(temp, target)));
                    }
                    else room.Temperature = drifted;
                }
            }
            int plants = 0, grown = 0, rotted = 0, deteriorated = 0, fuel = 0, batteries = 0, animals = 0;
            int foodSpoiled = 0, animalDeaths = 0;
            bool colonyChunk = snapshot.Zones.Count > 0
                || snapshot.Things.Any(t => t is Building && t.Spawned && t.Map == map && t.Faction == Faction.OfPlayer);
            var growthFactors = new Dictionary<ThingDef, float>();
            // Plants start at a random age (as vanilla), so many reach their lifespan over a gap; one batched removal
            // instead of a whole-map list scan per plant (5 s for one fixture chunk).
            var deadPlants = new List<Thing>();
            void UpdatePlant(Plant plant)
            {
                if (plant.LifeStage == PlantLifeStage.Sowing) return;
                plants++; plant.Age += elapsed;
                if (!plant.Blighted && !plant.Position.Roofed(map) && plant.LifeStage == PlantLifeStage.Growing)
                {
                    if (!growthFactors.TryGetValue(plant.def, out float factor))
                    {
                        foreach (float temp in temperatures) factor += PlantUtility.GrowthRateFactorFor_Temperature(plant.def, temp) / samples;
                        growthFactors.Add(plant.def, factor);
                    }
                    float before = plant.Growth;
                    bool wasMature = plant.LifeStage == PlantLifeStage.Mature;
                    plant.Growth += elapsed / (60000f * plant.def.plant.growDays) * .55f * plant.GrowthRateFactor_Fertility * factor;
                    if (plant.Growth > before)
                    {
                        grown++;
                        if ((!wasMature && plant.LifeStage == PlantLifeStage.Mature) || (int)(before * 10f) != (int)(plant.Growth * 10f))
                            LastChangedVisuals = true;
                    }
                }
                // Vanilla: past its lifespan a plant takes 0.005 HP of rot per tick until it dies.
                int dying = PlantLifespanDamage(elapsed, plant.Age, plant.def.plant.LifespanTicks, plant.def.plant.LimitedLifespan);
                if (dying >= plant.HitPoints) deadPlants.Add(plant);
                else { if (dying > 0) plant.HitPoints -= dying; checkMakeLeafless(plant); }
            }
            if (snapshot.PackedPlants != null && snapshot.PackedPlants.Length > 0)
            {
                var tg = map.thingGrid;
                var seenPacked = new HashSet<Plant>(ReferenceEqualityComparer.Instance);
                for (int i = 0; i < snapshot.PackedPlants.Length; i++)
                {
                    ref readonly var pp = ref snapshot.PackedPlants[i];
                    var cell = snapshot.CellAt(pp.CellIndex);
                    string defName = snapshot.Palette[pp.DefIndex - 1];
                    var list = tg.ThingsListAtFast(cell);
                    for (int k = 0; k < list.Count; k++)
                    {
                        if (list[k] is Plant plant && plant.Spawned && plant.Map == map && !plant.sown && plant.def.defName == defName && seenPacked.Add(plant))
                        {
                            UpdatePlant(plant);
                            break;
                        }
                    }
                }
            }
            foreach (var thing in snapshot.Things)
            {
                if (!thing.Spawned || thing.Map != map) continue;
                var rot = thing.TryGetComp<CompRottable>();
                if (rot != null && rot.Active)
                {
                    float before = rot.RotProgress;
                    var room = refrigeratedRotRates.Count > 0 ? thing.Position.GetRoom(map) : null;
                    float rate = room != null && refrigeratedRotRates.TryGetValue(room, out float roomRate) ? roomRate : meanRot;
                    bool freshFood = colonyChunk && thing.def.category == ThingCategory.Item
                        && thing.def.IsNutritionGivingIngestible && rot.Stage == RotStage.Fresh;
                    rot.RotProgress += rate * elapsed;
                    if (rot.RotProgress > before) rotted++;
                    if (freshFood && rot.Stage != RotStage.Fresh) foodSpoiled += thing.stackCount;
                    if (rot.Stage != RotStage.Fresh && rot.PropsRot.rotDestroys) thing.Destroy(DestroyMode.Vanish);
                    else
                    {
                        // Count whole progress-day boundaries in each damaging stage, without iterating days.
                        float damage = RotDamage(before, rot.RotProgress, rot.PropsRot.TicksToRotStart, rot.PropsRot.TicksToDessicated, rot.PropsRot.rotDamagePerDay, rot.PropsRot.dessicatedDamagePerDay);
                        int hp = thing.HitPoints - Mathf.FloorToInt(damage);
                        if (hp <= 0) thing.Destroy(DestroyMode.Vanish); else if (damage > 0) thing.HitPoints = hp;
                    }
                }
                if (!thing.Spawned) continue;
                if (thing is Plant plant)
                {
                    UpdatePlant(plant);
                    continue;
                }
                if (thing is Pawn pawn)
                {
                    if (!pawn.RaceProps.Humanlike)
                    {
                        bool playerAnimal = pawn.RaceProps.Animal && pawn.Faction == Faction.OfPlayer && !pawn.Dead;
                        pawn.ageTracker.AgeTickMothballed(elapsed);
                        if (playerAnimal && pawn.Dead) animalDeaths++;
                        animals++;
                    }
                    continue;
                }
                // As vanilla SteadyEnvironmentEffects.TryDoDeteriorate: the thing itself, plus a corpse's worn apparel.
                bool roofed = thing.Position.Roofed(map), outdoors = thing.GetRoom()?.UsesOutdoorTemperature ?? false;
                var terrain = thing.Position.GetTerrain(map);
                float rain = roofed ? 1f : Mathf.Lerp(1f, 5f, map.weatherManager.RainRate);
                bool Deteriorate(Thing t)
                {
                    float weatherFactor = roofed || !t.def.deteriorateFromEnvironmentalEffects ? 1f : Mathf.Lerp(1f, 5f, meanRain) / rain;
                    int damage = Mathf.FloorToInt(SteadyEnvironmentEffects.FinalDeteriorationRate(t, roofed, outdoors, terrain) * weatherFactor * elapsed / 60000f);
                    if (damage > 0) t.TakeDamage(new DamageInfo(DamageDefOf.Deterioration, damage));
                    return damage > 0;
                }
                if (thing is Corpse corpse && corpse.InnerPawn.apparel != null)
                    foreach (var apparel in corpse.InnerPawn.apparel.WornApparel.ToList()) Deteriorate(apparel);
                if (thing.def.CanEverDeteriorate && Deteriorate(thing)) deteriorated++;
                if (!thing.Spawned) continue;
                var refuelable = thing.TryGetComp<CompRefuelable>();
                if (refuelable != null && !refuelable.Props.consumeFuelOnlyWhenUsed && !refuelable.Props.externalTicking
                    && (!refuelable.Props.consumeFuelOnlyWhenPowered || (thing.TryGetComp<CompPowerTrader>()?.PowerOn ?? false))
                    && (thing.TryGetComp<CompFlickable>()?.SwitchIsOn ?? true))
                {
                    float amount = Math.Min(refuelable.Fuel, refuelable.Props.fuelConsumptionRate / 60000f * elapsed);
                    if (amount > 0) { refuelable.ConsumeFuel(amount); fuel++; }
                }
                var battery = thing.TryGetComp<CompPowerBattery>();
                if (battery != null) batteries++;
            }
            if (deadPlants.Count > 0)
            {
                LastChangedVisuals = true;
                BatchRemoval.Run(map, deadPlants, () => { foreach (var p in deadPlants) if (p.Spawned) p.Destroy(DestroyMode.Vanish); });
            }
            if (ApplySnow(map, snapshot, temperatures, snowRates, elapsed)) LastChangedVisuals = true;
            int regrown = Regrow(map, snapshot, elapsed);
            if (rotted > 0 || deteriorated > 0 || regrown > 0) LastChangedVisuals = true;
            animalDeaths += FeedAnimals(map, snapshot, elapsed);
            if (SelfTest.Enabled) SelfTest.Info($"catchup chunk=({snapshot.X},{snapshot.Z}) elapsedDays={elapsed / 60000f:F2} meanTemp={meanTemp:F2} plants={plants} grown={grown} died={deadPlants.Count} rotted={rotted} deteriorated={deteriorated} fuel={fuel} batteries={batteries} animals={animals} ms={timer.Elapsed.TotalMilliseconds:F2}");
            if (SelfTest.Enabled && SelfTest.Mode == "catchup") SelfTest.Info($"catchup: regrown={regrown}");
            if (AwayEvents.Resolve(map, snapshot, elapsed, colonyChunk ? deteriorated : 0, animalDeaths, foodSpoiled))
                LastChangedVisuals = true;
        }
    }
}
