using HarmonyLib;
using Verse;

namespace OpenWorld
{
    /// <summary>
    /// Optional (on by default): lifts vanilla's 10-cell no-build and 5-cell no-zone borders inside Open World windows.
    /// Vanilla measures them from the physical map edge, which in a moving window is a seam inside the world, not its end.
    /// With the setting on, a cell in a live slot is never in the border, except the columns and rows on either side of
    /// the moving wrap edge, so no footprint can join chunks from opposite sides of the window. Pending and unowned
    /// slots, and every map that isn't a playing window, keep vanilla's answer.
    /// </summary>
    public static class NoBuildBorder
    {
        public static bool Enabled = true;

        /// <summary>The border answer for one window cell, or null to keep vanilla's. <paramref name="eastEdge"/> and
        /// <paramref name="northEdge"/> are the last local column and row before the wrap edge, or -1 without one.</summary>
        internal static bool? Restricted(bool live, int x, int z, int eastEdge, int northEdge, int size)
            => live ? FlanksWrapEdge(x, eastEdge, size) || FlanksWrapEdge(z, northEdge, size) : null;

        // A footprint crosses the wrap edge only if it holds both the edge's last cell and the next one. When the wrap
        // edge lies on the physical edge, the next cell is out of bounds and vanilla's bounds check already refuses it.
        internal static bool FlanksWrapEdge(int v, int edge, int size) => edge >= 0 && edge < size - 1 && (v == edge || v == edge + 1);

        static bool? Restricted(Map map, IntVec3 c)
        {
            if (!Enabled || Current.ProgramState != ProgramState.Playing || !Windows.TryGetInitialized(map, out var w) ||
                w.Building || !c.InBounds(map)) return null;
            int slot = c.z / GlobalGrid.ChunkSize * w.Slots + c.x / GlobalGrid.ChunkSize;
            bool live = (w.Owned.Count == 0 || w.Owned[slot]) && !w.Pending.Contains(slot);
            return Restricted(live, c.x, c.z, w.EastEdge, w.NorthEdge, w.Size);
        }

        static bool Lifted(Map map) => Enabled && Current.ProgramState == ProgramState.Playing && Windows.IsWindow(map);

        // Both postfixes run last, so another mod's border-removal postfix can't reopen the wrap edge's flanks.
        [HarmonyPatch(typeof(GenGrid), nameof(GenGrid.InNoBuildEdgeArea))]
        static class Patch_Build
        {
            [HarmonyPriority(Priority.Last)]
            static void Postfix(IntVec3 c, Map map, ref bool __result) => __result = Restricted(map, c) ?? __result;
        }

        [HarmonyPatch(typeof(GenGrid), nameof(GenGrid.InNoZoneEdgeArea))]
        static class Patch_Zone
        {
            [HarmonyPriority(Priority.Last)]
            static void Postfix(IntVec3 c, Map map, ref bool __result) => __result = Restricted(map, c) ?? __result;
        }

        // Monument markers test their whole rectangle at once.
        [HarmonyPatch(typeof(CellRect), nameof(CellRect.InNoBuildEdgeArea))]
        static class Patch_Rect
        {
            static void Postfix(ref CellRect __instance, Map map, ref bool __result)
            {
                if (!Lifted(map) || __instance.IsEmpty) return;
                bool any = false;
                foreach (var c in __instance) any |= c.InNoBuildEdgeArea(map);
                __result = any;
            }
        }

        // The lines mark the physical edge's border, which no longer applies.
        [HarmonyPatch(typeof(GenDraw), nameof(GenDraw.DrawNoBuildEdgeLines))]
        static class Patch_BuildLines { static bool Prefix() => !Lifted(Find.CurrentMap); }

        [HarmonyPatch(typeof(GenDraw), nameof(GenDraw.DrawNoZoneEdgeLines))]
        static class Patch_ZoneLines { static bool Prefix() => !Lifted(Find.CurrentMap); }
    }
}
