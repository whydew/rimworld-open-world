using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    public static class CatchUp
    {
        public static bool Enabled = true;
        static readonly Action<Plant> checkMakeLeafless = AccessTools.MethodDelegate<Action<Plant>>(AccessTools.Method(typeof(Plant), "CheckMakeLeafless"));

        // Called only for stored chunks, after spawning and rebuilding rooms. Never ticks a map.
        public static void Apply(Map map, ChunkSnapshot snapshot, int elapsed)
        {
            if (!Enabled || elapsed <= 0) return;
            var timer = Stopwatch.StartNew();
            int tile = GlobalGrid.Current.TileAtChunk(snapshot.X, snapshot.Z);
            int samples = Mathf.Clamp(elapsed / 60000, 1, 24);
            var temperatures = new float[samples];
            float meanTemp = 0, meanRot = 0;
            for (int i = 0; i < samples; i++)
            {
                // Include both endpoints; a one-sample gap uses its midpoint.
                int offset = samples == 1 ? elapsed / 2 : (int)((long)elapsed * i / (samples - 1));
                float temp = GenTemperature.GetTemperatureFromSeasonAtTile(snapshot.UnloadTick + offset + Find.TickManager.gameStartAbsTick, tile);
                temperatures[i] = temp; meanTemp += temp / samples;
                meanRot += GenTemperature.RotRateAtTemperature(temp) / samples;
            }
            float outdoor = GenTemperature.GetTemperatureFromSeasonAtTile(Find.TickManager.TicksAbs, tile);
            var rooms = new HashSet<Room>();
            foreach (var c in snapshot.Cells)
            {
                var room = c.GetRoom(map);
                if (room != null && rooms.Add(room) && !room.UsesOutdoorTemperature)
                    room.Temperature = Mathf.Lerp(room.Temperature, outdoor, 1f - (float)Math.Exp(-elapsed / 30000.0));
            }
            int plants = 0, grown = 0, rotted = 0, deteriorated = 0, fuel = 0, batteries = 0, animals = 0;
            var growthFactors = new Dictionary<ThingDef, float>();
            foreach (var thing in snapshot.Things)
            {
                if (!thing.Spawned || thing.Map != map) continue;
                var rot = thing.TryGetComp<CompRottable>();
                if (rot != null && rot.Active)
                {
                    float before = rot.RotProgress;
                    rot.RotProgress += meanRot * elapsed;
                    if (rot.RotProgress > before) rotted++;
                    if (rot.Stage != RotStage.Fresh && rot.PropsRot.rotDestroys) thing.Destroy(DestroyMode.Vanish);
                    else
                    {
                        // Count whole progress-day boundaries in each damaging stage, without iterating days.
                        float start = rot.PropsRot.TicksToRotStart, dry = rot.PropsRot.TicksToDessicated;
                        int Days(float lo, float hi) => Math.Max(0, Mathf.FloorToInt(hi / 60000f) - Mathf.FloorToInt(lo / 60000f));
                        float damage = Days(Math.Max(before, start), Math.Min(rot.RotProgress, dry)) * rot.PropsRot.rotDamagePerDay
                            + Days(Math.Max(before, dry), rot.RotProgress) * rot.PropsRot.dessicatedDamagePerDay;
                        int hp = thing.HitPoints - Mathf.FloorToInt(damage);
                        if (hp <= 0) thing.Destroy(DestroyMode.Vanish); else if (damage > 0) thing.HitPoints = hp;
                    }
                }
                if (!thing.Spawned) continue;
                if (thing is Plant plant)
                {
                    if (plant.Blighted || plant.LifeStage == PlantLifeStage.Sowing) continue;
                    plants++; plant.Age += elapsed;
                    if (!plant.Position.Roofed(map) && plant.LifeStage == PlantLifeStage.Growing)
                    {
                        if (!growthFactors.TryGetValue(plant.def, out float factor))
                        {
                            foreach (float temp in temperatures) factor += PlantUtility.GrowthRateFactorFor_Temperature(plant.def, temp) / samples;
                            growthFactors.Add(plant.def, factor);
                        }
                        float before = plant.Growth;
                        plant.Growth += elapsed / (60000f * plant.def.plant.growDays) * .55f * plant.GrowthRateFactor_Fertility * factor;
                        if (plant.Growth > before) grown++;
                    }
                    if (plant.def.plant.LimitedLifespan && plant.Age > plant.def.plant.LifespanTicks) plant.Destroy(DestroyMode.Vanish);
                    else checkMakeLeafless(plant);
                    continue;
                }
                if (thing is Pawn pawn)
                {
                    if (!pawn.RaceProps.Humanlike) { pawn.ageTracker.AgeTickMothballed(elapsed); animals++; }
                    continue;
                }
                if (thing.def.CanEverDeteriorate)
                {
                    float rate = SteadyEnvironmentEffects.FinalDeteriorationRate(thing);
                    if (!thing.Position.Roofed(map)) rate /= Mathf.Lerp(1f, 5f, map.weatherManager.RainRate);
                    int damage = Mathf.FloorToInt(rate * elapsed / 60000f);
                    if (damage > 0) { thing.TakeDamage(new DamageInfo(DamageDefOf.Deterioration, damage)); deteriorated++; }
                }
                if (!thing.Spawned) continue;
                var refuelable = thing.TryGetComp<CompRefuelable>();
                if (refuelable != null && !refuelable.Props.consumeFuelOnlyWhenUsed && !refuelable.Props.consumeFuelOnlyWhenPowered && !refuelable.Props.externalTicking
                    && (thing.TryGetComp<CompFlickable>()?.SwitchIsOn ?? true))
                {
                    float amount = Math.Min(refuelable.Fuel, refuelable.Props.fuelConsumptionRate / 60000f * elapsed);
                    if (amount > 0) { refuelable.ConsumeFuel(amount); fuel++; }
                }
                var battery = thing.TryGetComp<CompPowerBattery>();
                if (battery != null) { battery.DrawPower(Math.Min(battery.StoredEnergy, 5f * CompPower.WattsToWattDaysPerTick * elapsed)); batteries++; }
            }
            if (SelfTest.Enabled) SelfTest.Info($"catchup chunk=({snapshot.X},{snapshot.Z}) elapsedDays={elapsed / 60000f:F2} meanTemp={meanTemp:F2} plants={plants} grown={grown} rotted={rotted} deteriorated={deteriorated} fuel={fuel} batteries={batteries} animals={animals} ms={timer.Elapsed.TotalMilliseconds:F2}");
        }
    }
}
