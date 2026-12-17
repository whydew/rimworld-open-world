using HarmonyLib;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    // Rotation uses the difference between positions. Move the target into the
    // pawn's coordinate frame without changing the cell stored by its job.
    [HarmonyPatch(typeof(Pawn_RotationTracker))]
    static class PawnFacing
    {
        internal static IntVec3 Offset(Map map, IntVec3 from, IntVec3 to)
        {
            var w = CylinderRender.ActiveWindow(map);
            if (w == null || w.Fixed || !from.InBounds(map) || !to.InBounds(map)) return IntVec3.Zero;
            return (w.GlobalCell(to) - w.GlobalCell(from)) - (to - from);
        }

        [HarmonyPrefix, HarmonyPatch("FaceAdjacentCell")]
        static void Step(Pawn ___pawn, ref IntVec3 c) => c += Offset(___pawn.Map, ___pawn.Position, c);

        [HarmonyPrefix, HarmonyPatch(nameof(Pawn_RotationTracker.FaceCell))]
        static void Cell(Pawn ___pawn, ref IntVec3 c) => Step(___pawn, ref c);

        [HarmonyPrefix, HarmonyPatch(nameof(Pawn_RotationTracker.Face))]
        static void Position(Pawn ___pawn, ref Vector3 p)
        {
            p += Offset(___pawn.Map, ___pawn.Position, p.ToIntVec3()).ToVector3();
        }
    }
}
