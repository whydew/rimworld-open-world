using HarmonyLib;
using Verse;

namespace OpenWorld
{
    // As Above So Below 2 stacks a new colony map into floors, several bands of rows tall. A window's cells are the
    // world's chunks, so the start window must keep its square size. The mod already supports single-floor maps.
    static class AsAboveSoBelowCompat
    {
        internal static void Install(Harmony harmony)
        {
            if (!ModsConfig.IsActive("astryl.asabovesobelow2")) return;
            var layout = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandedGeneration"), "LayoutFor");
            if (layout == null) { Log.Warning("[OpenWorld] Unrecognized As Above So Below 2. Open World windows may be stacked into floors."); return; }
            harmony.Patch(layout, prefix: new HarmonyMethod(typeof(AsAboveSoBelowCompat), nameof(SingleFloor)));
        }

        static bool SingleFloor(MapGeneratorDef generator, ref object __result)
        {
            if (generator?.defName is not ("OpenWorld_Start" or "OpenWorld_Window")) return true;
            __result = null;
            return false;
        }
    }
}
