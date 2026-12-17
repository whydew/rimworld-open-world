using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    // Perspective Shift moves the pawn directly, bypassing the normal path follower.
    static class PerspectiveShiftCompat
    {
        internal static void Install(Harmony harmony)
        {
            if (!ModsConfig.IsActive("ferny.perspectiveshift")) return;
            var avatar = AccessTools.TypeByName("PerspectiveShift.Avatar");
            var movement = avatar?.GetMethod("ProcessMovement", BindingFlags.NonPublic | BindingFlags.Instance);
            var margin = avatar?.GetMethod("IsWalkableWithMargin", BindingFlags.NonPublic | BindingFlags.Instance);
            var camera = avatar?.GetMethod("UpdateCamera");
            if (movement == null || margin == null || camera == null ||
                avatar.GetField("pawn")?.FieldType != typeof(Pawn) ||
                avatar.GetField("physicsPosition")?.FieldType != typeof(Vector3?))
            {
                Log.Warning("[OpenWorld] Unrecognized Perspective Shift avatar. Skipping movement compatibility.");
                return;
            }
            HarmonyMethod Patch(string name) => new HarmonyMethod(typeof(PerspectiveShiftCompat), name);
            harmony.Patch(margin, transpiler: Patch(nameof(MovementCells)));
            harmony.Patch(movement, transpiler: Patch(nameof(MovementCells)), postfix: Patch(nameof(WrapPhysics)));
            harmony.Patch(camera, transpiler: Patch(nameof(CameraEasing)), postfix: Patch(nameof(SyncCamera)));
        }

        // Use the same projection for collision margins, terrain cost, doors and destination.
        // Floor before wrapping so a position just west of zero belongs to the last column.
        static IntVec3 MovementCell(Vector3 pos, Pawn pawn)
        {
            var w = CylinderRender.ActiveWindow(pawn.Map);
            if (w == null || w.Fixed) return pos.ToIntVec3();
            var from = pawn.Position;
            var global = w.GlobalCell(from);
            global.x += Mathf.FloorToInt(pos.x) - from.x;
            global.z += Mathf.FloorToInt(pos.z) - from.z;
            int x = GlobalGrid.FloorDiv(global.x, GlobalGrid.ChunkSize);
            int z = GlobalGrid.FloorDiv(global.z, GlobalGrid.ChunkSize);
            if (!w.Owns(x, z) || w.Pending.Contains(w.SlotIndex(x, z))) return IntVec3.Invalid;
            return w.LocalCell(global);
        }

        static IEnumerable<CodeInstruction> MovementCells(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var convert = AccessTools.Method(typeof(IntVec3Utility), nameof(IntVec3Utility.ToIntVec3), new[] { typeof(Vector3) });
            foreach (var ins in instructions)
            {
                if (ins.Calls(convert))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(ins);
                    yield return new CodeInstruction(OpCodes.Ldfld, original.DeclaringType.GetField("pawn"));
                    ins.operand = AccessTools.Method(typeof(PerspectiveShiftCompat), nameof(MovementCell));
                }
                yield return ins;
            }
        }

        static Vector3 Wrap(Vector3 pos, int size)
        {
            pos.x = Mathf.Repeat(pos.x, size);
            pos.z = Mathf.Repeat(pos.z, size);
            return pos;
        }

        static void WrapPhysics(Pawn ___pawn, ref Vector3? ___physicsPosition)
        {
            if (___physicsPosition is Vector3 pos && CylinderRender.ActiveWindow(___pawn.Map) is { Fixed: false } w)
                ___physicsPosition = Wrap(pos, w.Size);
        }

        // Ease toward the visible copy, then keep the driver's stored position local.
        static Vector3 Ease(Vector3 from, Vector3 to, float t)
        {
            var w = CylinderRender.ActiveWindow(Find.CurrentMap);
            if (w == null || w.Fixed || !CylinderRender.TryGetSlotOffset(w, to.ToIntVec3(), out int x, out int z))
                return Vector3.Lerp(from, to, t);
            return Wrap(Vector3.Lerp(from, to + new Vector3(x, 0, z), t), w.Size);
        }

        static IEnumerable<CodeInstruction> CameraEasing(IEnumerable<CodeInstruction> instructions)
        {
            var lerp = AccessTools.Method(typeof(Vector3), nameof(Vector3.Lerp));
            foreach (var ins in instructions)
            {
                if (ins.Calls(lerp)) ins.operand = AccessTools.Method(typeof(PerspectiveShiftCompat), nameof(Ease));
                yield return ins;
            }
        }

        // UpdateCamera writes rootPos and the transform after CameraDriver.Update.
        static void SyncCamera(Pawn ___pawn)
        {
            if (___pawn?.Map == Find.CurrentMap && CylinderRender.ActiveWindow(Find.CurrentMap) is { Fixed: false } w)
                CylinderRender.SyncFromCameraRoot(w);
        }
    }
}
