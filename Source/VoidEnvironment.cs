using HarmonyLib;
using RimWorld;
using Verse;

namespace OpenWorld
{
    // Unloaded terrain has no room, holds no snow or sand and has no terrain
    // effects. Keep vanilla's cell order, weather noise seeding and callbacks.
    [HarmonyPatch(typeof(SteadyEnvironmentEffects), "DoCellSteadyEffects")]
    static class Patch_VoidEnvironment
    {
        static bool Prefix(IntVec3 c, Map ___map, float ___snowRate, float ___sandRate)
        {
            if (___snowRate > 0.001f || ___sandRate > 0.001f || c.GetTerrain(___map)?.defName != "OpenWorld_Void")
                return true;
            ___map.gameConditionManager.DoSteadyEffects(c, ___map);
            GasUtility.DoSteadyEffects(c, ___map);
            return false;
        }
    }
}
