using HarmonyLib;
using RimWorld;
using Verse;

namespace OpenWorld
{
    // Unloaded void cells hold no room, snow, sand, gas, temp terrain or wild plants.
    public static class VoidEnvironment
    {
        public static bool Enabled = true;
        static TerrainDef voidDef;
        internal static TerrainDef VoidTerrain => voidDef ??= DefDatabase<TerrainDef>.GetNamed("OpenWorld_Void");

        internal static bool IsVoid(Map map, IntVec3 c)
        {
            var ci = map.cellIndices;
            return ci.Contains(c) && map.terrainGrid.topGrid[ci.CellToIndex(c)] == VoidTerrain;
        }
    }

    [HarmonyPatch(typeof(SteadyEnvironmentEffects), "DoCellSteadyEffects")]
    static class Patch_VoidEnvironment
    {
        static bool Prefix(IntVec3 c, Map ___map) =>
            !VoidEnvironment.Enabled || !VoidEnvironment.IsVoid(___map, c);
    }

    [HarmonyPatch(typeof(TempTerrainManager), "DoCellSteadyEffects")]
    static class Patch_VoidTempTerrain
    {
        static bool Prefix(IntVec3 c, Map ___map) =>
            !VoidEnvironment.Enabled || !VoidEnvironment.IsVoid(___map, c);
    }

    [HarmonyPatch(typeof(WildPlantSpawner), nameof(WildPlantSpawner.GetDesiredPlantsCountAt))]
    static class Patch_VoidWildPlantDesired
    {
        static bool Prefix(IntVec3 forCell, Map ___map, ref float __result)
        {
            if (!VoidEnvironment.Enabled || !VoidEnvironment.IsVoid(___map, forCell)) return true;
            __result = 0f;
            return false;
        }
    }

    [HarmonyPatch(typeof(WildPlantSpawner), "CanRegrowAt")]
    static class Patch_VoidWildPlantRegrow
    {
        static bool Prefix(IntVec3 c, Map ___map, ref bool __result)
        {
            if (!VoidEnvironment.Enabled || !VoidEnvironment.IsVoid(___map, c)) return true;
            __result = false;
            return false;
        }
    }
}
