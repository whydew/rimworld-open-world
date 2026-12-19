using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Noise;

namespace OpenWorld
{
    public static partial class CatchUp
    {
        static readonly AccessTools.FieldRef<WildPlantSpawner, float> desiredPlants = AccessTools.FieldRefAccess<WildPlantSpawner, float>("calculatedWholeMapNumDesiredPlants");

        public static (float rain, float snow) ExpectedWeather(int tile, float temperature, float daysSinceSettle)
        {
            float total = 0, rain = 0, snow = 0;
            var info = Find.WorldGrid[tile];
            foreach (var entry in info.PrimaryBiome.baseWeatherCommonalities)
            {
                var w = entry.weather;
                if (!w.temperatureRange.Includes(temperature) || ((int)w.favorability < 2 && daysSinceSettle < 8) || w.minMonolithLevel > 0) continue;
                float weight = entry.commonality * (w.commonalityRainfallFactor?.Evaluate(info.rainfall) ?? 1f);
                if (weight <= 0) continue;
                total += weight; rain += weight * w.rainRate; snow += weight * w.snowRate;
            }
            return total > 0 ? (rain / total, snow / total) : (0f, 0f);
        }

        internal static float SnowCellStep(float startDepth, float[] temperatures, float[] snowRates, float checks, float noiseFactor)
        {
            float depth = startDepth;
            for (int i = 0; i < temperatures.Length; i++)
            {
                float temp = temperatures[i];
                float melt = temp < 0 ? 0 : temp < 10 ? temp * temp * .0058f * .1f : temp * .0058f;
                depth = Mathf.Clamp01(depth + checks * ((snowRates[i] > .001f ? .046f * snowRates[i] * noiseFactor : 0) - melt));
            }
            return depth;
        }

        static bool ApplySnow(Map map, ChunkSnapshot snapshot, float[] temperatures, float[] snowRates, int elapsed)
        {
            bool changed = false;
            // Vanilla's spatial noise uses a random map seed; use a chunk seed so slot reuse cannot change the result.
            var noise = new Perlin(.03999999910593033, 2, .5, 5,
                Gen.HashCombineInt(Gen.HashCombineInt(snapshot.X, snapshot.Z), snapshot.UnloadTick), QualityMode.Medium);
            float checks = Mathf.CeilToInt(map.Area * .0006f) / (float)map.Area * elapsed / temperatures.Length;
            foreach (var c in snapshot.Cells)
            {
                if (c.Roofed(map)) continue;
                var edifice = c.GetEdifice(map);
                if (!c.GetTerrain(map).holdSnowOrSand || (edifice != null && !SnowGrid.CanCoexistWithSnow(edifice.def))) continue;
                float startDepth = map.snowGrid.GetDepth(c), noiseFactor = Mathf.Max(.5f, (noise.GetValue(c) + 1) * .5f);
                float depth = SnowCellStep(startDepth, temperatures, snowRates, checks, noiseFactor);
                if (depth != startDepth) changed = true;
                map.snowGrid.SetDepth(c, depth);
            }
            return changed;
        }

        static int Regrow(Map map, ChunkSnapshot snapshot, int elapsed)
        {
            var spawner = map.wildPlantSpawner;
            float density = spawner.CurrentPlantDensityFactor, chanceFromDensity = spawner.CachedChanceFromDensity;
            float desired = desiredPlants(spawner);
            double checks = elapsed * (double)Mathf.CeilToInt(map.Area * .0001f) / map.Area;
            int spawned = 0;
            foreach (var c in snapshot.Cells)
            {
                var roof = c.GetRoof(map);
                if (roof != null && !roof.isNatural) continue;
                if (c.GetPlant(map) != null || c.GetCover(map) != null || c.GetEdifice(map) != null) continue;
                float days = roof != null ? 130f : map.BiomeAt(c).wildPlantRegrowDays;
                float overridden = spawner.OverrideDensityForFertilityCurve.Evaluate(map.fertilityGrid.FertilityAt(c));
                float p = Mathf.Clamp01(overridden > 0 ? overridden : chanceFromDensity) * (days <= 0 ? 1 : Mathf.Clamp01(10000f / (days * 60000f)));
                // TickInternal has no growing-season or temperature gate. CheckSpawn applies the plant/cell filters.
                if (Rand.Value < 1 - Math.Pow(1 - p, checks) && spawner.CheckSpawnWildPlantAt(c, density, desired, setRandomGrowth: true)) spawned++;
            }
            return spawned;
        }

        static List<Building_Cooler> ApplyPower(Map map, ChunkSnapshot snapshot, HashSet<IntVec3> cells, int elapsed, float meanSun)
        {
            map.powerNetManager.UpdatePowerNetsAndConnections_First();
            var batteries = snapshot.Things.Where(t => t.Spawned && t.Map == map).Select(t => t.TryGetComp<CompPowerBattery>()).Where(b => b != null).ToList();
            var coolers = snapshot.Things.OfType<Building_Cooler>().Where(c => c.Spawned && c.Map == map)
                .Where(c => snapshot.PoweredCoolers?.Contains(c.thingIDNumber) ?? true)
                .Select(c => c.GetComp<CompPowerTrader>()).Where(c => c.PowerNet != null).ToLookup(c => c.PowerNet);
            List<Building_Cooler> poweredCoolers = null;
            var balanced = new HashSet<CompPowerBattery>();
            float duration = CompPower.WattsToWattDaysPerTick * elapsed;
            float loss = 5f * CompPower.WattsToWattDaysPerTick * elapsed;
            foreach (var net in batteries.Select(b => b.PowerNet).Where(n => n != null).Concat(coolers.Select(g => g.Key)).Distinct())
            {
                if (!net.transmitters.Concat(net.connectors).Concat(net.powerComps).Concat(net.batteryComps).All(c => cells.Contains(c.parent.Position))) continue;
                bool CanRun(CompPowerTrader comp) => FlickUtility.WantsToBeOn(comp.parent) && !comp.parent.IsBrokenDown()
                    && (comp.parent.TryGetComp<CompAutoPowered>()?.WantsToBeOn ?? true)
                    && !(comp.parent.TryGetComp<CompStunnable>()?.StunHandler.Stunned ?? false);
                float watts = 0;
                bool intermittentGeneration = false;
                foreach (var comp in net.powerComps)
                {
                    if (!CanRun(comp)) continue;
                    float output = comp.PowerOutput;
                    if (comp is CompPowerPlantSolar solar)
                    {
                        output = -solar.Props.PowerConsumption * meanSun * solar.parent.OccupiedRect().Count(c => !c.Roofed(map)) / solar.parent.OccupiedRect().Area;
                        intermittentGeneration |= output > 0 && net.batteryComps.Count == 0;
                    }
                    else if (comp.parent is Building_Cooler)
                    {
                        if (!coolers[net].Contains(comp)) continue;
                        output = -comp.Props.PowerConsumption;
                    }
                    else if (output > 0 && !comp.PowerOn) continue;
                    var fuel = comp.parent.TryGetComp<CompRefuelable>();
                    if (output > 0 && fuel != null)
                    {
                        float burn = fuel.Props.fuelConsumptionRate * elapsed / 60000f;
                        output *= burn > 0 ? Mathf.Clamp01(fuel.Fuel / burn) : fuel.HasFuel ? 1 : 0;
                        intermittentGeneration |= output > 0 && fuel.Fuel < burn;
                    }
                    watts += output;
                }
                float energy = watts * duration;
                var ordered = net.batteryComps.OrderBy(b => b.parent.thingIDNumber).ToList();
                foreach (var battery in ordered)
                {
                    balanced.Add(battery);
                    if (energy >= 0)
                    {
                        float before = battery.StoredEnergy, efficiency = battery.Props.efficiency;
                        float amount = battery.parent.IsBrokenDown() || battery.StunnedByEMP || efficiency <= 0 ? 0
                            : Math.Min(energy, (battery.Props.storedEnergyMax - before + loss) / efficiency);
                        float target = Mathf.Clamp(before + amount * efficiency - loss, 0, battery.Props.storedEnergyMax);
                        if (target > before) battery.AddEnergy((target - before) / efficiency);
                        else battery.DrawPower(before - target);
                        energy -= amount;
                    }
                    else
                    {
                        battery.DrawPower(Math.Min(battery.StoredEnergy, loss));
                        if (battery.parent.IsBrokenDown() || battery.StunnedByEMP) continue;
                        float amount = Math.Min(-energy, battery.StoredEnergy);
                        battery.DrawPower(amount); energy += amount;
                    }
                }
                if (energy < 0)
                    foreach (var comp in net.powerComps.Where(c => c.PowerOutput < 0 || c.parent is Building_Cooler)) comp.PowerOn = false;
                else if (!intermittentGeneration && !map.gameConditionManager.ElectricityDisabled(map))
                    foreach (var cooler in coolers[net].Where(CanRun))
                    {
                        cooler.PowerOn = true;
                        (poweredCoolers ??= new List<Building_Cooler>()).Add((Building_Cooler)cooler.parent);
                    }
            }
            foreach (var battery in batteries.Where(b => !balanced.Contains(b))) battery.DrawPower(Math.Min(battery.StoredEnergy, loss));
            return poweredCoolers;
        }

        static int FeedAnimals(Map map, ChunkSnapshot snapshot, int elapsed)
        {
            var animals = snapshot.Things.OfType<Pawn>().Where(p => p.Spawned && !p.Dead && p.Map == map && p.RaceProps.Animal && p.Faction == Faction.OfPlayer && p.needs?.food != null).OrderBy(p => p.thingIDNumber).ToList();
            if (animals.Count == 0) return 0;
            int deaths = 0;
            var things = snapshot.Cells.SelectMany(c => c.GetThingList(map)).Distinct().OrderBy(t => t.thingIDNumber).ToList();
            foreach (var pawn in animals)
            {
                var food = pawn.needs.food;
                float rate = Need_Food.BaseHungerRate(pawn.ageTracker.CurLifeStage, pawn.def), wanted = rate * elapsed;
                // An animal with food at hand keeps eating, so it ends the gap as full as that food allows.
                float available = food.CurLevel, full = wanted + food.MaxLevel;
                var district = pawn.Position.GetDistrict(map);
                foreach (var thing in things.OrderBy(t => t is Plant ? 1 : 0))
                {
                    if (available >= full) break;
                    if (!thing.Spawned || thing.Map != map || thing.def.category == ThingCategory.Pawn || thing is Corpse || !thing.def.IsNutritionGivingIngestible
                        || !thing.IngestibleNow || !pawn.RaceProps.CanEverEat(thing) || !pawn.WillEat(thing) || thing.IsForbidden(pawn)
                        || district == null || thing.Position.GetDistrict(map) != district) continue;
                    if (FoodUtility.NutritionForEater(pawn, thing) <= 0) continue;
                    while (thing.Spawned && available < full && thing.IngestibleNow)
                    {
                        float eaten = thing.Ingested(pawn, full - available);
                        if (eaten <= 0) break;
                        available += eaten;
                    }
                }
                food.CurLevel = Mathf.Clamp(available - wanted, 0, food.MaxLevel);
                float starvingTicks = rate > 0 ? Mathf.Max(0, wanted - available) / rate : 0;
                if (starvingTicks > 0)
                {
                    float severity = starvingTicks / 150f * .0011325f * Mathf.Lerp(.8f, 1.2f, Rand.ValueSeeded(pawn.thingIDNumber ^ 0x26EF7A));
                    HealthUtility.AdjustSeverity(pawn, HediffDefOf.Malnutrition, severity);
                    if (pawn.Dead) deaths++;
                    else food.lastNonStarvingTick = Find.TickManager.TicksGame - Mathf.CeilToInt(starvingTicks);
                }
            }
            return deaths;
        }
    }
}
