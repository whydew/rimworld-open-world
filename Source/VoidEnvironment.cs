using System;
using HarmonyLib;
using RimWorld;
using Unity.Collections;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    // Unloaded void cells hold no room, snow, sand, gas, temp terrain or wild plants.
    public static class VoidEnvironment
    {
        static TerrainDef voidDef;
        static Map cachedMap;
        static TerrainDef[] cachedTopGrid;
        static int cachedSizeX, cachedSizeZ;

        internal static TerrainDef VoidTerrain => voidDef ??= DefDatabase<TerrainDef>.GetNamed("OpenWorld_Void");

        internal static void ClearCache(Map map = null)
        {
            if (map == null || ReferenceEquals(map, cachedMap))
            {
                cachedMap = null;
                cachedTopGrid = null;
            }
        }

        internal static bool IsVoid(Map map, IntVec3 c)
        {
            if (!ReferenceEquals(map, cachedMap))
            {
                cachedMap = map;
                cachedTopGrid = map.terrainGrid.topGrid;
                var size = map.Size;
                cachedSizeX = size.x;
                cachedSizeZ = size.z;
            }
            return (uint)c.x < (uint)cachedSizeX && (uint)c.z < (uint)cachedSizeZ &&
                cachedTopGrid[c.z * cachedSizeX + c.x] == VoidTerrain;
        }
    }

    [HarmonyPatch(typeof(SteadyEnvironmentEffects), nameof(SteadyEnvironmentEffects.SteadyEnvironmentEffectsTick))]
    static class Patch_SteadyEnvironmentEffectsTick
    {
        static readonly AccessTools.FieldRef<SteadyEnvironmentEffects, Map> mapRef =
            AccessTools.FieldRefAccess<SteadyEnvironmentEffects, Map>("map");
        static readonly AccessTools.FieldRef<SteadyEnvironmentEffects, int> cycleIndexRef =
            AccessTools.FieldRefAccess<SteadyEnvironmentEffects, int>("cycleIndex");
        static readonly AccessTools.FieldRef<SteadyEnvironmentEffects, float> outdoorMeltRef =
            AccessTools.FieldRefAccess<SteadyEnvironmentEffects, float>("outdoorMeltAmount");
        static readonly AccessTools.FieldRef<SteadyEnvironmentEffects, float> snowRateRef =
            AccessTools.FieldRefAccess<SteadyEnvironmentEffects, float>("snowRate");
        static readonly AccessTools.FieldRef<SteadyEnvironmentEffects, float> rainRateRef =
            AccessTools.FieldRefAccess<SteadyEnvironmentEffects, float>("rainRate");
        static readonly AccessTools.FieldRef<SteadyEnvironmentEffects, float> sandRateRef =
            AccessTools.FieldRefAccess<SteadyEnvironmentEffects, float>("sandRate");
        static readonly AccessTools.FieldRef<FogGrid, NativeBitArray> fogBitsRef =
            AccessTools.FieldRefAccess<FogGrid, NativeBitArray>("fogGrid");
        static readonly Action<SteadyEnvironmentEffects> rollForRainFire =
            AccessTools.MethodDelegate<Action<SteadyEnvironmentEffects>>(AccessTools.Method(typeof(SteadyEnvironmentEffects), "RollForRainFire"));
        static readonly Func<SteadyEnvironmentEffects, float, float> meltAmountAt =
            AccessTools.MethodDelegate<Func<SteadyEnvironmentEffects, float, float>>(AccessTools.Method(typeof(SteadyEnvironmentEffects), "MeltAmountAt"));
        static readonly Action<SteadyEnvironmentEffects, IntVec3> doCellSteadyEffects =
            AccessTools.MethodDelegate<Action<SteadyEnvironmentEffects, IntVec3>>(AccessTools.Method(typeof(SteadyEnvironmentEffects), "DoCellSteadyEffects"));

        static bool Prefix(SteadyEnvironmentEffects __instance)
        {
            var map = mapRef(__instance);
            if (!Windows.TryGetInitialized(map, out _)) return true;

            if (Find.TickManager.TicksGame % 97f == 0f && Rand.Chance(0.02f))
                rollForRainFire(__instance);
            float melt = meltAmountAt(__instance, map.mapTemperature.OutdoorTemp);
            float snowRate = map.weatherManager.SnowRate;
            float rainRate = map.weatherManager.RainRate;
            float sandRate = map.weatherManager.SandRate;
            outdoorMeltRef(__instance) = melt;
            snowRateRef(__instance) = snowRate;
            rainRateRef(__instance) = rainRate;
            sandRateRef(__instance) = sandRate;

            bool noPrecip = snowRate <= 0.001f && map.snowGrid.TotalDepth <= 0f &&
                (!ModsConfig.OdysseyActive || (sandRate <= 0.001f && map.sandGrid.TotalDepth <= 0f));
            var voidDef = VoidEnvironment.VoidTerrain;
            var topGrid = map.terrainGrid.topGrid;
            var fogBits = fogBitsRef(map.fogGrid);
            int sizeX = map.Size.x;
            int area = map.Area;
            int num = Mathf.CeilToInt(area * 0.0006f);
            ref int cycle = ref cycleIndexRef(__instance);
            var order = map.cellsInRandomOrder;
            for (int i = 0; i < num; i++)
            {
                if (cycle >= area) cycle = 0;
                var c = order.Get(cycle);
                int idx = c.z * sizeX + c.x;
                if (topGrid[idx] != voidDef && !(noPrecip && fogBits.IsSet(idx) && Dormancy.IsDormantCell(map, c)))
                    doCellSteadyEffects(__instance, c);
                cycle++;
            }
            return false;
        }
    }

    [HarmonyPatch(typeof(TempTerrainManager), "DoCellSteadyEffects")]
    static class Patch_VoidTempTerrain
    {
        static bool Prefix(IntVec3 c, Map ___map) =>
            !VoidEnvironment.IsVoid(___map, c);
    }

    // Floodwater on a void cell would make the void walkable.
    [HarmonyPatch(typeof(Flood), "CanFloodPotentiallySpreadInto")]
    static class Patch_VoidFloodSpread
    {
        static void Postfix(IntVec3 cell, Thing __instance, ref bool __result)
        {
            if (__result && VoidEnvironment.IsVoid(__instance.Map, cell)) __result = false;
        }
    }

    [HarmonyPatch(typeof(WildPlantSpawner), nameof(WildPlantSpawner.GetDesiredPlantsCountAt))]
    static class Patch_VoidWildPlantDesired
    {
        static bool Prefix(IntVec3 forCell, Map ___map, ref float __result)
        {
            if (!VoidEnvironment.IsVoid(___map, forCell)) return true;
            __result = 0f;
            return false;
        }
    }

    [HarmonyPatch(typeof(WildPlantSpawner), "CanRegrowAt")]
    static class Patch_VoidWildPlantRegrow
    {
        static bool Prefix(IntVec3 c, Map ___map, ref bool __result)
        {
            if (!VoidEnvironment.IsVoid(___map, c)) return true;
            __result = false;
            return false;
        }
    }
}
