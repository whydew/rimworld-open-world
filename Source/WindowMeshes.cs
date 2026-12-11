using System;
using System.Diagnostics;
using HarmonyLib;
using Verse;

namespace OpenWorld
{
    [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.RegenerateEverythingNow))]
    static class Patch_LazyWindowMeshes
    {
        public static double LastMilliseconds;
        static readonly AccessTools.FieldRef<MapDrawer, Map> map = AccessTools.FieldRefAccess<MapDrawer, Map>("map");
        static readonly AccessTools.FieldRef<MapDrawer, Section[,]> sections = AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections");
        static readonly Action<MapDrawer> initialize = AccessTools.MethodDelegate<Action<MapDrawer>>(AccessTools.Method(typeof(MapDrawer), "EnsureGlobalLayersInitialized"));
        static bool Prefix(MapDrawer __instance)
        {
            var m = map(__instance);
            if (!m.GetComponent<Window>().LazyMeshes) return true;
            m.GetComponent<Window>().LazyMeshes = false; var timer = Stopwatch.StartNew();
            initialize(__instance);
            int width = (m.Size.x + Section.Size - 1) / Section.Size, height = (m.Size.z + Section.Size - 1) / Section.Size;
            var grid = sections(__instance) ?? (sections(__instance) = new Section[width, height]);
            foreach (var layer in __instance.GlobalLayers)
                if (layer.Visible) { layer.Regenerate(); layer.RefreshSubMeshBounds(); }
            for (int x = 0; x < width; x++)
                for (int z = 0; z < height; z++)
                {
                    grid[x, z] ??= new Section(new IntVec3(x, 0, z), m);
                    grid[x, z].dirtyFlags = ulong.MaxValue;
                    // Ghost sections may be drawn before their first normal TryUpdate.
                    grid[x, z].TryUpdate(CellRect.Empty);
                }
            LastMilliseconds = timer.Elapsed.TotalMilliseconds; return false;
        }
    }
    // Match wild-plant generation: defer the room-dependent leafless check until the plant's long tick.
    [HarmonyPatch(typeof(RimWorld.Plant), "CheckMakeLeafless")]
    static class Patch_SettlementPlantRooms { static bool Prefix() => !Settlements.Generating; }
}
