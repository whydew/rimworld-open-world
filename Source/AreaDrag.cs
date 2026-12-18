using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;

namespace OpenWorld
{
    // Keep the shape, measurements and highlight in camera space. Convert to map cells
    // only when the designator asks about a cell or commits the drag.
    [HarmonyPatch(typeof(DesignationDragger))]
    static class AreaDrag
    {
        static Window AreaWindow() =>
            Find.DesignatorManager.SelectedDesignator?.DrawStyleCategory == DrawStyleCategoryDefOf.Areas
                ? CylinderRender.ActiveWindow(Find.CurrentMap) : null;

        static IntVec3 anchor;

        [HarmonyPatch(nameof(DesignationDragger.StartDrag)), HarmonyPostfix]
        static void RememberStart(IntVec3 ___startDragCell)
        {
            var w = AreaWindow();
            if (w != null)
                anchor = ___startDragCell.InBounds(w.map) ? w.GlobalCell(___startDragCell) : IntVec3.Invalid;
        }

        [HarmonyPatch("GetCurrentBoundary"), HarmonyPrefix]
        static bool Boundary(DesignationDragger __instance, ref (IntVec3 start, IntVec3 end) __result)
        {
            var w = AreaWindow();
            if (w == null) return true;
            var mouse = UI.MouseCell();
            if (!mouse.InBounds(w.map) || (__instance.Dragging && (anchor == IntVec3.Invalid || !Loaded(w, anchor))))
            {
                // Never build a rectangle between the invalid fog sentinel and a real cell.
                __result = (IntVec3.Invalid, IntVec3.Invalid);
                return false;
            }

            var end = w.GlobalCell(mouse);
            var start = __instance.Dragging ? anchor : end;
            if (Find.DesignatorManager.SelectedStyle.canSnap && KeyBindingDefOf.Designator_ShapeSnap.IsDown)
                end = SnapSquare(start, end);
            CylinderRender.GetActiveBase(w, out int bx, out int bz);
            var origin = new IntVec3(bx, 0, bz);
            __result = (start - origin, end - origin);
            return false;
        }

        internal static IntVec3 SnapSquare(IntVec3 start, IntVec3 end)
        {
            int dx = end.x - start.x, dz = end.z - start.z;
            int side = System.Math.Max(System.Math.Abs(dx), System.Math.Abs(dz));
            return new IntVec3(start.x + (dx < 0 ? -side : side), end.y, start.z + (dz < 0 ? -side : side));
        }

        static bool Loaded(Window w, IntVec3 global)
        {
            int x = GlobalGrid.FloorDiv(global.x, GlobalGrid.ChunkSize);
            int z = GlobalGrid.FloorDiv(global.z, GlobalGrid.ChunkSize);
            return w.Owns(x, z) && !w.Pending.Contains(w.SlotIndex(x, z));
        }

        static bool ToLocal(Window w, ref IntVec3 cell)
        {
            CylinderRender.GetActiveBase(w, out int bx, out int bz);
            cell.x += bx;
            cell.z += bz;
            if (!Loaded(w, cell)) return false;
            cell = w.LocalCell(cell);
            return true;
        }

        [HarmonyPatch("TryAddDragCell"), HarmonyPrefix]
        static bool Commit(ref IntVec3 c)
        {
            var w = AreaWindow();
            return w == null || ToLocal(w, ref c);
        }

        static CellRect Clip(ref CellRect view, Map map) =>
            AreaWindow() == null ? view.ClipInsideMap(map) : view;

        static AcceptanceReport CanHighlight(Designator designator, IntVec3 cell)
        {
            var w = AreaWindow();
            if (w != null && !ToLocal(w, ref cell)) return false;
            return designator.CanDesignateCell(cell);
        }

        // A visible copy can lie outside [0, Size). Retain vanilla view culling,
        // sound, highlight rendering and designator-specific acceptance checks.
        [HarmonyPatch(nameof(DesignationDragger.DraggerUpdate)), HarmonyTranspiler]
        static IEnumerable<CodeInstruction> Preview(IEnumerable<CodeInstruction> instructions)
        {
            var clip = AccessTools.Method(typeof(CellRect), nameof(CellRect.ClipInsideMap));
            var can = AccessTools.Method(typeof(Designator), nameof(Designator.CanDesignateCell));
            int clips = 0, checks = 0;
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(clip))
                {
                    instruction.operand = AccessTools.Method(typeof(AreaDrag), nameof(Clip));
                    clips++;
                }
                else if (instruction.Calls(can))
                {
                    instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(AreaDrag), nameof(CanHighlight));
                    checks++;
                }
                yield return instruction;
            }
            if (clips != 1 || checks != 1)
                Log.Error($"[OpenWorld] Unexpected drag preview calls: clip={clips}, acceptance={checks}");
        }
    }
}
