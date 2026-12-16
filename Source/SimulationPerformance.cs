using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace OpenWorld
{
    public static class SimulationPerformance
    {
        public static bool WildAnimalScalingEnabled = true;
        public static bool PlantMatureSkipEnabled = true;

        internal static int LiveChunks(Window w)
        {
            if (w.Owned.Count == 0) return w.LiveSlots * w.LiveSlots;
            int count = 0;
            for (int i = 0; i < w.Owned.Count; i++)
                if (w.Owned[i]) count++;
            return count;
        }

        static bool GrowthSeasonNowIfGrowing(IntVec3 c, Map map, ThingDef def, Plant plant) =>
            (!PlantMatureSkipEnabled || plant.LifeStage == PlantLifeStage.Growing) &&
            PlantUtility.GrowthSeasonNow(c, map, def);

        [HarmonyPatch(typeof(WildAnimalSpawner), "DesiredTotalAnimalWeight", MethodType.Getter)]
        static class Patch_WildAnimalDesiredWeight
        {
            static void Postfix(Map ___map, ref float __result)
            {
                if (!WildAnimalScalingEnabled || __result <= 0f) return;
                if (___map?.GetComponent<Window>() is not { Initialized: true } w) return;
                int liveArea = LiveChunks(w) * (GlobalGrid.ChunkSize * GlobalGrid.ChunkSize);
                if (liveArea <= 0) __result = 0f;
                else if (liveArea < ___map.Area) __result *= (float)liveArea / ___map.Area;
            }
        }

        [HarmonyPatch(typeof(WildAnimalSpawner), nameof(WildAnimalSpawner.WildAnimalSpawnerTick))]
        static class Patch_WildAnimalSpawnerTick
        {
            static bool Prefix(Map ___map)
            {
                if (!WildAnimalScalingEnabled) return true;
                if (___map?.GetComponent<Window>() is not { Initialized: true } w) return true;
                return LiveChunks(w) > 0;
            }
        }

        [HarmonyPatch(typeof(Plant), nameof(Plant.TickLong))]
        static class Patch_PlantMatureGrowthSkip
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var growthSeasonNow = AccessTools.Method(typeof(PlantUtility), nameof(PlantUtility.GrowthSeasonNow),
                    new[] { typeof(IntVec3), typeof(Map), typeof(ThingDef) });
                var replacement = AccessTools.Method(typeof(SimulationPerformance), nameof(GrowthSeasonNowIfGrowing));
                foreach (var inst in instructions)
                {
                    if (inst.Calls(growthSeasonNow))
                    {
                        yield return new CodeInstruction(OpCodes.Ldarg_0);
                        yield return new CodeInstruction(OpCodes.Call, replacement);
                    }
                    else
                    {
                        yield return inst;
                    }
                }
            }
        }
    }
}
