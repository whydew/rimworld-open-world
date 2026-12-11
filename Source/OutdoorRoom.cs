using System;
using System.Collections.Generic;
using HarmonyLib;
using Verse;

namespace OpenWorld
{
    // A window's open ground is one room of up to ~560k cells, and every region rebuild while a slot loads
    // reshapes it. Vanilla then counts its whole open roof (UsesOutdoorTemperature: no map edge on the torus)
    // and averages a new room's temperature over every cell: ~20 ms per rebuild, many rebuilds per recycle.
    static class OutdoorRoom
    {
        // A room this large with a chunk's worth of sky is outdoors.
        const int LargeCells = 10000, OpenSky = 2500;
        static readonly Func<Room, int, int> openRoofStopAt =
            AccessTools.MethodDelegate<Func<Room, int, int>>(AccessTools.Method(typeof(Room), "OpenRoofCountStopAt"));
        static bool Large(Room room) => Windows.IsWindow(room.Map) && room.CellCount > LargeCells;

        [HarmonyPatch(typeof(Room), nameof(Room.UsesOutdoorTemperature), MethodType.Getter)]
        static class Patch_Outdoor
        {
            static bool Prefix(Room __instance, ref bool __result)
            {
                if (__instance.Dereferenced || __instance.TouchesMapEdge || !Large(__instance)) return true;
                __result = openRoofStopAt(__instance, OpenSky) >= OpenSky;
                return false;
            }
        }

        // Merging districts moves each region with District.AddRegion, whose duplicate guard is a List.Contains
        // over the target: O(regions²) when a new chunk joins two large districts. Region.District's setter
        // already rules out duplicates.
        [HarmonyPatch(typeof(District), nameof(District.AddRegion))]
        static class Patch_AddRegion
        {
            static bool Prefix(District __instance, Region r, List<Region> ___regions, ref int ___numRegionsTouchingMapEdge)
            {
                var map = __instance.Map;
                if (!Windows.IsWindow(map)) return true;
                ___regions.Add(r);
                if (r.touchesMapEdge) ___numRegionsTouchingMapEdge++;
                if (___regions.Count == 1) map.regionGrid.allDistricts.Add(__instance);
                return false;
            }
        }

        // RemoveRegion scans the region list twice (Contains, then Remove); once is enough. A large district
        // keeps regions after the removal, so vanilla's empty-district cleanup can't apply.
        [HarmonyPatch(typeof(District), nameof(District.RemoveRegion))]
        static class Patch_RemoveRegion
        {
            static bool Prefix(District __instance, Region r, List<Region> ___regions, ref int ___numRegionsTouchingMapEdge)
            {
                if (___regions.Count < 64 || !Windows.IsWindow(__instance.Map)) return true;
                if (!___regions.Remove(r)) Log.Error("Tried to remove region from District but this region is not here. region=" + r + ", district=" + __instance);
                else if (r.touchesMapEdge) ___numRegionsTouchingMapEdge--;
                return false;
            }
        }

        [HarmonyPatch(typeof(TemperatureVacuumCache), nameof(TemperatureVacuumCache.TryGetAverageCachedRoomTempVacuum))]
        static class Patch_NewRoomTemperature
        {
            static bool Prefix(Room r, ref float temperature, ref float vacuum, ref bool __result)
            {
                if (!Large(r) || !r.UsesOutdoorTemperature) return true;
                temperature = r.Map.mapTemperature.OutdoorTemp; vacuum = 0f; __result = true;
                return false;
            }
        }
    }
}
