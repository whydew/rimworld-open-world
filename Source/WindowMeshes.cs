using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using Unity.Collections;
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

    // Empty Sand/Snow/FogOfWar/Shadow layers allocate ~30-70 KB per section in MakeBaseGeometry
    // or pre-sized vertex lists before finding zero active cells. Skip them on window maps.
    static class Patch_EmptySectionLayers
    {
        static readonly AccessTools.FieldRef<SectionLayer, Section> sectionOf =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");
        static readonly AccessTools.FieldRef<SandGrid, NativeArray<float>> sandDepth =
            AccessTools.FieldRefAccess<SandGrid, NativeArray<float>>("depthGrid");
        static readonly AccessTools.FieldRef<SnowGrid, NativeArray<float>> snowDepth =
            AccessTools.FieldRefAccess<SnowGrid, NativeArray<float>>("depthGrid");
        static readonly AccessTools.FieldRef<FogGrid, NativeBitArray> fogBits =
            AccessTools.FieldRefAccess<FogGrid, NativeBitArray>("fogGrid");

        static void Bounds(SectionLayer layer, int margin, out Map map, out int minX, out int maxX, out int minZ, out int maxZ)
        {
            var s = sectionOf(layer);
            map = s.map;
            var r = s.CellRect;
            minX = Math.Max(0, r.minX - margin);
            maxX = Math.Min(map.Size.x - 1, r.maxX + margin);
            minZ = Math.Max(0, r.minZ - margin);
            maxZ = Math.Min(map.Size.z - 1, r.maxZ + margin);
        }

        static bool DisableIfEmpty(SectionLayer layer)
        {
            var subs = layer.subMeshes;
            for (int i = 0; i < subs.Count; i++) subs[i].disabled = true;
            return false;
        }

        [HarmonyPatch(typeof(SectionLayer_Sand), nameof(SectionLayer_Sand.Regenerate))]
        static class Sand
        {
            static bool Prefix(SectionLayer_Sand __instance)
            {
                var map = sectionOf(__instance).map;
                if (!Windows.IsWindow(map)) return true;
                if (!ModsConfig.OdysseyActive || map.sandGrid.TotalDepth <= 0f) return DisableIfEmpty(__instance);
                Bounds(__instance, 1, out _, out int minX, out int maxX, out int minZ, out int maxZ);
                var grid = sandDepth(map.sandGrid);
                var ci = map.cellIndices;
                for (int z = minZ; z <= maxZ; z++)
                    for (int x = minX; x <= maxX; x++)
                        if (grid[ci.CellToIndex(x, z)] > 0.01f) return true;
                return DisableIfEmpty(__instance);
            }
        }

        [HarmonyPatch(typeof(SectionLayer_Snow), nameof(SectionLayer_Snow.Regenerate))]
        static class Snow
        {
            static bool Prefix(SectionLayer_Snow __instance)
            {
                var map = sectionOf(__instance).map;
                if (!Windows.IsWindow(map)) return true;
                if (map.snowGrid.TotalDepth <= 0f) return DisableIfEmpty(__instance);
                Bounds(__instance, 1, out _, out int minX, out int maxX, out int minZ, out int maxZ);
                var grid = snowDepth(map.snowGrid);
                var ci = map.cellIndices;
                for (int z = minZ; z <= maxZ; z++)
                    for (int x = minX; x <= maxX; x++)
                        if (grid[ci.CellToIndex(x, z)] > 0.01f) return true;
                return DisableIfEmpty(__instance);
            }
        }

        [HarmonyPatch(typeof(SectionLayer_FogOfWar), nameof(SectionLayer_FogOfWar.Regenerate))]
        static class FogOfWar
        {
            static bool Prefix(SectionLayer_FogOfWar __instance)
            {
                var map = sectionOf(__instance).map;
                if (!Windows.IsWindow(map)) return true;
                Bounds(__instance, 1, out _, out int minX, out int maxX, out int minZ, out int maxZ);
                var grid = fogBits(map.fogGrid);
                var ci = map.cellIndices;
                for (int z = minZ; z <= maxZ; z++)
                    for (int x = minX; x <= maxX; x++)
                        if (grid.IsSet(ci.CellToIndex(x, z))) return true;
                return DisableIfEmpty(__instance);
            }
        }

        [HarmonyPatch]
        static class SunShadows
        {
            static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
            {
                var m = AccessTools.DeclaredMethod(AccessTools.TypeByName("Verse.SectionLayer_SunShadows"), "Regenerate");
                if (m != null) yield return m;
            }
            static bool Prefix(SectionLayer __instance)
            {
                var map = sectionOf(__instance).map;
                if (!Windows.IsWindow(map) || __instance.subMeshes.Count > 0) return true;
                Bounds(__instance, 0, out _, out int minX, out int maxX, out int minZ, out int maxZ);
                var edifices = map.edificeGrid.InnerArray;
                var ci = map.cellIndices;
                for (int z = minZ; z <= maxZ; z++)
                    for (int x = minX; x <= maxX; x++)
                    {
                        var b = edifices[ci.CellToIndex(x, z)];
                        if (b != null && b.def.staticSunShadowHeight > 0f) return true;
                    }
                return false;
            }
        }

        [HarmonyPatch(typeof(SectionLayer_EdgeShadows), nameof(SectionLayer_EdgeShadows.Regenerate))]
        static class EdgeShadows
        {
            static bool Prefix(SectionLayer_EdgeShadows __instance)
            {
                var map = sectionOf(__instance).map;
                if (!Windows.IsWindow(map) || __instance.subMeshes.Count > 0) return true;
                Bounds(__instance, 1, out _, out int minX, out int maxX, out int minZ, out int maxZ);
                var edifices = map.edificeGrid.InnerArray;
                var ci = map.cellIndices;
                for (int z = minZ; z <= maxZ; z++)
                    for (int x = minX; x <= maxX; x++)
                    {
                        var b = edifices[ci.CellToIndex(x, z)];
                        if (b != null && b.def.castEdgeShadows) return true;
                    }
                return false;
            }
        }
    }
}
