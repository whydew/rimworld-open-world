using HarmonyLib;
using RimWorld.Planet;
using Verse;

namespace OpenWorld
{
    // Map Preview draws the vanilla map of a tile. On the surface Open World generates its own continuous terrain and
    // never makes that map, so the preview would show land that isn't there. Orbit keeps its vanilla maps and previews.
    static class MapPreviewCompat
    {
        internal const string Toolbar = "MapPreview.MapPreviewToolbar";

        // Its assemblies load after the mods' constructors.
        internal static void Install(Harmony harmony)
        {
            if (!ModsConfig.IsActive("m00nl1ght.mappreview")) return;
            LongEventHandler.ExecuteWhenFinished(() =>
            {
                var should = AccessTools.Method(AccessTools.TypeByName("MapPreview.WorldInterfaceManager"), "ShouldPreviewForTile");
                if (should == null) { Log.Warning("[OpenWorld] Unrecognized Map Preview. It previews vanilla maps of surface tiles."); return; }
                harmony.Patch(should, postfix: new HarmonyMethod(typeof(MapPreviewCompat), nameof(NotOnSurface)));
            });
        }

        static void NotOnSurface(PlanetTile tileId, ref bool __result)
        {
            if (__result && tileId.Layer == Find.WorldGrid?.Surface) __result = false;
        }
    }
}
