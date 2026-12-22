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
            InstallControls(harmony, avatar);
        }

        static void InstallControls(Harmony harmony, System.Type avatar)
        {
            var controls = new HarmonyMethod(typeof(PerspectiveShiftCompat), nameof(ControlCoordinates));
            void Patch(System.Type type, string name, string guard = null)
            {
                var method = type?.GetMethod(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (method == null)
                {
                    Log.Warning($"[OpenWorld] Missing Perspective Shift method {name}, skipping compatibility patch.");
                    return;
                }
                harmony.Patch(method, prefix: guard == null ? null : new HarmonyMethod(typeof(PerspectiveShiftCompat), guard),
                    transpiler: controls);
            }
            Patch(avatar, "HandleLeftClickInt", nameof(ValidClick));
            Patch(avatar, "EvaluateJobTargetInt", nameof(ValidHover));
            foreach (string name in new[] { "IsTargetInRange", "IsWithinInteractionRange", "TryAutoPickupMinifiedItem",
                "TryHandleFloatMenu", "FindItemHintAt", "EvaluateCarriedTarget", "HasIngredientsWithCarried",
                "LogHarvestGate", "RotateTowardsMouse", "HandleFiring" })
                Patch(avatar, name);
            Patch(AccessTools.TypeByName("PerspectiveShift.HaulAIUtility_PawnCanAutomaticallyHaul_Patch"), "Prefix");
            var vehicle = AccessTools.TypeByName("PerspectiveShift.VehicleControl");
            Patch(vehicle, "TryOrderAlong");
            Patch(vehicle, "NeedsNewOrder");
            VehicleSteering.InstallControls(harmony, vehicle);
        }

        // Open World returns Invalid over unloaded terrain. Neither the thing grid
        // nor the float-menu constructor accepts that sentinel.
        static bool ValidClick(Pawn ___pawn) =>
            CylinderRender.ActiveWindow(___pawn.Map) == null || UI.MouseCell().InBounds(___pawn.Map);

        static bool ValidHover(Pawn ___pawn, IntVec3 __0, ref Thing __1)
        {
            if (CylinderRender.ActiveWindow(___pawn.Map) == null || __0.InBounds(___pawn.Map)) return true;
            __1 = null;
            return false;
        }

        static IntVec3 Difference(IntVec3 to, IntVec3 from, Pawn pawn) =>
            to - from + PawnFacing.Offset(pawn.Map, from, to);

        static float Distance(IntVec3 a, IntVec3 b, Pawn pawn) => Difference(a, b, pawn).LengthHorizontal;

        static bool Adjacent(IntVec3 a, IntVec3 b, Pawn pawn) =>
            (a + PawnFacing.Offset(pawn.Map, b, a)).AdjacentTo8WayOrInside(b);

        static Vector3 FacingDirection(Vector3 target, Vector3 origin, Pawn pawn) =>
            target - origin + PawnFacing.Offset(pawn.Map, pawn.Position, target.ToIntVec3()).ToVector3();

        static Vector3 MouseForPawn(Pawn pawn)
        {
            var pos = UI.MouseMapPosition();
            var w = CylinderRender.ActiveWindow(pawn.Map);
            if (w != null && CylinderRender.TryGetSlotOffset(w, pawn.Position, out int x, out int z))
                pos -= new Vector3(x, 0, z);
            return pos;
        }

        static IntVec3 VehicleAim(Vector3 pos, Pawn pawn)
        {
            var cell = MovementCell(pos, pawn);
            // TryOrderAlong skips the current cell and tries a shorter look-ahead.
            return cell == IntVec3.Invalid ? pawn.Position : cell;
        }

        internal static IEnumerable<CodeInstruction> ControlCoordinates(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var distance = AccessTools.Method(typeof(IntVec3Utility), nameof(IntVec3Utility.DistanceTo), new[] { typeof(IntVec3), typeof(IntVec3) });
            var adjacent = AccessTools.Method(typeof(GenAdj), nameof(GenAdj.AdjacentTo8WayOrInside), new[] { typeof(IntVec3), typeof(IntVec3) });
            var subtract = AccessTools.Method(typeof(IntVec3), "op_Subtraction", new[] { typeof(IntVec3), typeof(IntVec3) });
            var direction = AccessTools.Method(typeof(Vector3), "op_Subtraction", new[] { typeof(Vector3), typeof(Vector3) });
            var mouse = AccessTools.Method(typeof(UI), nameof(UI.MouseMapPosition));
            var convert = AccessTools.Method(typeof(IntVec3Utility), nameof(IntVec3Utility.ToIntVec3), new[] { typeof(Vector3) });
            foreach (var ins in instructions)
            {
                string replacement = null;
                if (ins.Calls(distance)) replacement = nameof(Distance);
                else if (ins.Calls(adjacent)) replacement = nameof(Adjacent);
                else if (ins.Calls(subtract) && original.Name is "NeedsNewOrder" or "HasIngredientsWithCarried"
                    or "UpdateRotation" or "UpdateAngle" or "CalculateAngle") replacement = nameof(Difference);
                else if (ins.Calls(direction) && original.Name == "HandleFiring") replacement = nameof(FacingDirection);
                else if (ins.Calls(mouse) && original.Name == "RotateTowardsMouse") replacement = nameof(MouseForPawn);
                else if (ins.Calls(convert) && original.Name == "TryOrderAlong") replacement = nameof(VehicleAim);
                if (replacement != null)
                {
                    // Static vehicle and hauling methods take the pawn as their first argument.
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(ins);
                    if (!original.IsStatic && !typeof(Pawn).IsAssignableFrom(original.DeclaringType))
                        yield return new CodeInstruction(OpCodes.Ldfld, original.DeclaringType.GetField("pawn"));
                    ins.operand = AccessTools.Method(typeof(PerspectiveShiftCompat), replacement);
                }
                yield return ins;
            }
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
