using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using Verse;

namespace OpenWorld
{
    [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.RegenerateEverythingNow))]
    static class Patch_LazyWindowMeshes
    {
        public static double LastMilliseconds;
        public static double WorstMilliseconds;
        public static int LastSteps;
        static readonly AccessTools.FieldRef<MapDrawer, Map> map = AccessTools.FieldRefAccess<MapDrawer, Map>("map");
        static readonly AccessTools.FieldRef<MapDrawer, Section[,]> sections = AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections");
        static readonly Action<MapDrawer> initialize = AccessTools.MethodDelegate<Action<MapDrawer>>(AccessTools.Method(typeof(MapDrawer), "EnsureGlobalLayersInitialized"));
        static bool Prefix(MapDrawer __instance)
        {
            var m = map(__instance);
            if (!m.GetComponent<Window>().LazyMeshes) return true;
            foreach (var step in Steps(m)) { }
            return false;
        }
        public static IEnumerable<bool> Steps(Map m)
        {
            var drawer = m.mapDrawer;
            m.GetComponent<Window>().LazyMeshes = false;
            var timer = Stopwatch.StartNew(); double total = 0;
            WorstMilliseconds = 0; LastSteps = 0;
            void Lap()
            {
                double ms = timer.Elapsed.TotalMilliseconds; total += ms; WorstMilliseconds = Math.Max(WorstMilliseconds, ms); LastSteps++;
            }
            initialize(drawer);
            int width = (m.Size.x + Section.Size - 1) / Section.Size, height = (m.Size.z + Section.Size - 1) / Section.Size;
            var grid = sections(drawer) ?? (sections(drawer) = new Section[width, height]);
            Lap(); yield return true;
            foreach (var layer in drawer.GlobalLayers)
            {
                timer.Restart(); if (layer.Visible) { layer.Regenerate(); layer.RefreshSubMeshBounds(); }
                Lap(); yield return true;
            }
            timer.Restart();
            for (int x = 0; x < width; x++)
            {
                for (int z = 0; z < height; z++)
                {
                    grid[x, z] ??= new Section(new IntVec3(x, 0, z), m);
                    grid[x, z].dirtyFlags = ulong.MaxValue;
                    // Ghost sections may be drawn before their first normal TryUpdate.
                    grid[x, z].TryUpdate(CellRect.Empty);
                }
                if (timer.Elapsed.TotalMilliseconds >= 4 || x == width - 1) { Lap(); yield return true; timer.Restart(); }
            }
            LastMilliseconds = total;
        }
    }
    // A landmark scratch map never builds sections or global layers (WindowCreation.Steps); vanilla Dispose assumes both.
    [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.Dispose))]
    static class Patch_DisposeUnbuiltDrawer
    {
        static readonly AccessTools.FieldRef<MapDrawer, Section[,]> sections = AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections");
        static bool Prefix(MapDrawer __instance) => sections(__instance) != null;
    }
    // Vanilla caches blue-noise scatter points per map seed, so each new 750x750 window paid ~3 s on its first
    // terrain section. Every window has the same size, so all of them share one point set (built during the first load).
    [HarmonyPatch(typeof(SectionLayer_TerrainScatter), "GetScatPoints")]
    static class Patch_SharedScatterPoints
    {
        static readonly Dictionary<(int, IntVec3), List<IntVec3>> shared = new Dictionary<(int, IntVec3), List<IntVec3>>();
        static bool Prefix(Map map, ref List<IntVec3> __result)
        {
            if (map.GetComponent<Window>() == null) return true;
            return !shared.TryGetValue((Find.World.info.Seed, map.Size), out __result);
        }
        static void Postfix(Map map, List<IntVec3> __result)
        {
            if (map.GetComponent<Window>() != null) shared[(Find.World.info.Seed, map.Size)] = __result;
        }
    }
    // Match wild-plant generation: defer the room-dependent leafless check until the plant's long tick.
    [HarmonyPatch(typeof(RimWorld.Plant), "CheckMakeLeafless")]
    static class Patch_SettlementPlantRooms { static bool Prefix() => !Settlements.Generating; }
}
