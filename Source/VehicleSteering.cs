using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    // Vehicle Framework's region search cannot connect opposite sides of the
    // local grid. Supply a checked straight segment only for manual steering
    // across a wrap edge. Its follower still owns timing, fuel and collisions.
    // A footprint can't straddle the edge, so a multi-cell vehicle steps from
    // its last in-bounds cell to its first one on the far side.
    static class VehicleSteering
    {
        // Job instances can return to RimWorld's pool before a queued order starts.
        sealed record Segment(int JobId, int MapId, List<IntVec3> Nodes);
        static readonly ConditionalWeakTable<Job, Segment> segments = new();
        const int LookAhead = 15; // Perspective Shift VehicleControl.MaxLookAhead
        static Type vehicleType, pathType;
        static FieldInfo pather, nextCell;
        static MethodInfo movedPercent, moving;
        static MethodInfo standable, add, init, costs, accelerate;
        static FieldInfo pathField, controller, lastTarget;
        static object normal, fast;

        internal static void Install(Harmony harmony, Type control)
        {
            if (control == null || !ModsConfig.IsActive("smashphil.vehicleframework")) return;
            if (!TryInstall(harmony, control))
                Log.Warning("[OpenWorld] Unsupported Vehicle Framework API. Skipping cross-edge vehicle steering.");
        }

        static bool TryInstall(Harmony harmony, Type control)
        {
            vehicleType = AccessTools.TypeByName("Vehicles.VehiclePawn");
            pathType = AccessTools.TypeByName("Vehicles.VehiclePath");
            var follower = AccessTools.TypeByName("Vehicles.VehiclePathFollower");
            var ext = AccessTools.TypeByName("Vehicles.Ext_Vehicles");
            if (vehicleType == null || pathType == null || follower == null || ext == null) return false;
            standable = AccessTools.Method(AccessTools.TypeByName("Vehicles.GenGridVehicles"), "Standable", new[] { typeof(IntVec3), vehicleType, typeof(Map) });
            add = AccessTools.Method(pathType, "AddNode");
            init = AccessTools.Method(pathType, "Init", new[] { typeof(bool) });
            costs = AccessTools.Method(follower, "CalculatePathCosts");
            pathField = AccessTools.Field(follower, "curPath");
            lastTarget = AccessTools.Field(follower, "lastPathedTargetPosition");
            controller = AccessTools.Field(follower, "controller");
            accelerate = controller?.FieldType.GetMethod("Accelerate");
            var start = AccessTools.Method(follower, "StartPath", new[] { typeof(LocalTargetInfo), typeof(PathEndMode), typeof(bool) });
            var cost = AccessTools.Method(follower, "CostToMoveIntoCell", new[] { typeof(IntVec3), typeof(IntVec3) });
            if (cost == null || standable == null || add == null || init == null || costs == null || pathField == null ||
                lastTarget == null || accelerate == null || start == null) return false;
            var tween = AccessTools.TypeByName("Vehicles.VehicleTweener");
            pather = AccessTools.Field(vehicleType, "vehiclePather");
            nextCell = AccessTools.Field(follower, "nextCell");
            moving = AccessTools.PropertyGetter(follower, "Moving");
            movedPercent = tween?.GetMethod("MovedPercent");
            var order = AccessTools.Method(control, "TryOrderAlong");
            if (pather == null || nextCell == null || moving == null || movedPercent == null || order == null ||
                accelerate.GetParameters().Length != 3) return false;
            var throttle = accelerate.GetParameters()[1].ParameterType;
            if (!throttle.IsEnum || !Enum.TryParse(throttle, "Normal", out normal) || !Enum.TryParse(throttle, "Fast", out fast)) return false;
            var root = AccessTools.Method(tween, "TweenedPosRoot");
            var draw = AccessTools.Method(tween, "PreDrawPosCalculation");
            var rotate = AccessTools.Method(vehicleType, "UpdateRotation");
            var angle = AccessTools.Method(vehicleType, "UpdateAngle");
            var calculate = AccessTools.Method(AccessTools.TypeByName("Vehicles.PathingHelper"), "CalculateAngle");
            if (root == null || draw == null || rotate == null || angle == null || calculate == null) return false;
            HarmonyMethod Patch(string name) => new HarmonyMethod(typeof(VehicleSteering), name);
            harmony.Patch(order, prefix: Patch(nameof(Order)));
            harmony.Patch(start, prefix: Patch(nameof(Begin)), postfix: Patch(nameof(UseSegment)));
            harmony.Patch(root, postfix: Patch(nameof(TweenRoot)));
            harmony.Patch(cost, postfix: Patch(nameof(HopCost)));
            harmony.Patch(draw, prefix: Patch(nameof(AlignSpring)));
            var delta = new HarmonyMethod(typeof(PerspectiveShiftCompat), nameof(PerspectiveShiftCompat.ControlCoordinates));
            harmony.Patch(rotate, transpiler: delta);
            harmony.Patch(angle, transpiler: delta);
            harmony.Patch(calculate, transpiler: delta);
            return true;
        }

        static void TweenRoot(object __instance, Pawn ___vehicle, ref Vector3 __result)
        {
            if (CylinderRender.ActiveWindow(___vehicle.Map) is not { Fixed: false }) return;
            var follower = pather.GetValue(___vehicle);
            if (follower == null) return;
            var next = (IntVec3)nextCell.GetValue(follower);
            var shift = PawnFacing.Offset(___vehicle.Map, ___vehicle.Position, next);
            if (shift != IntVec3.Zero) __result += shift.ToVector3() * (float)movedPercent.Invoke(__instance, null);
        }

        // Pay for every cell a cross-edge step covers, so the vehicle keeps its speed.
        static void HopCost(Pawn ___vehicle, IntVec3 from, IntVec3 to, ref float __result)
        {
            var d = to - from + PawnFacing.Offset(___vehicle.Map, from, to);
            int cells = Mathf.Max(Mathf.Abs(d.x), Mathf.Abs(d.z));
            if (cells > 1) __result *= cells;
        }

        internal static Vector3 AlignSpringPos(Vector3 tweenedPos, IntVec3 cell, int size)
        {
            if (Mathf.Abs(tweenedPos.x - cell.x) > size / 2f) tweenedPos.x += Mathf.Sign(cell.x - tweenedPos.x) * size;
            if (Mathf.Abs(tweenedPos.z - cell.z) > size / 2f) tweenedPos.z += Mathf.Sign(cell.z - tweenedPos.z) * size;
            return tweenedPos;
        }

        // When the vehicle enters the next cell, its spring still uses the old origin.
        static void AlignSpring(Pawn ___vehicle, ref Vector3 ___tweenedPos)
        {
            if (CylinderRender.ActiveWindow(___vehicle.Map) is not { Fixed: false } w) return;
            ___tweenedPos = AlignSpringPos(___tweenedPos, ___vehicle.Position, w.Size);
        }

        static bool Order(Pawn vehicle, Vector3 heading, ref bool __result)
        {
            if (!vehicleType.IsInstanceOfType(vehicle) || CylinderRender.ActiveWindow(vehicle.Map) is not { Fixed: false } w) return true;
            var start = vehicle.Position;
            var origin = w.GlobalCell(start);
            var end = origin + new IntVec3(Mathf.RoundToInt(heading.x * LookAhead), 0, Mathf.RoundToInt(heading.z * LookAhead));
            if (w.LocalCell(end) - start == end - origin) return true;
            var nodes = new List<IntVec3> { start };
            // Vehicle Framework takes the footprint's rotation from each step's sign, and some
            // of its checks use the unwrapped step, so accept any rotation the heading allows.
            var rotations = new List<Rot4>();
            if (Mathf.Abs(heading.x) * LookAhead >= 0.5f) rotations.AddRange(new[] { Rot4.East, Rot4.West });
            if (Mathf.Abs(heading.z) * LookAhead >= 0.5f) rotations.AddRange(new[] { Rot4.North, Rot4.South });
            var size = vehicle.def.Size;
            bool CellClear(IntVec3 global)
            {
                var local = w.LocalCell(global);
                int x = GlobalGrid.FloorDiv(global.x, GlobalGrid.ChunkSize);
                int z = GlobalGrid.FloorDiv(global.z, GlobalGrid.ChunkSize);
                return w.Owns(x, z) && !w.Pending.Contains(w.SlotIndex(x, z)) && w.GlobalCell(local) == global &&
                    (bool)standable.Invoke(null, new object[] { local, vehicle, w.map });
            }
            bool Clear(IntVec3 global)
            {
                foreach (var rot in rotations)
                    foreach (var cell in GenAdj.OccupiedRect(global, rot, size))
                        if (!CellClear(cell)) return false;
                return true;
            }
            bool Inside(IntVec3 local)
            {
                foreach (var rot in rotations)
                {
                    var rect = GenAdj.OccupiedRect(local, rot, size);
                    if (rect.minX < 0 || rect.minZ < 0 || rect.maxX >= w.Size || rect.maxZ >= w.Size) return false;
                }
                return true;
            }
            var prev = origin;
            for (int i = 1; i <= LookAhead; i++)
            {
                var next = origin + new IntVec3(Mathf.RoundToInt(heading.x * i), 0, Mathf.RoundToInt(heading.z * i));
                if (next == prev) continue;
                if (!Clear(next) || (next.x != prev.x && next.z != prev.z &&
                    (!Clear(new IntVec3(next.x, 0, prev.z)) || !Clear(new IntVec3(prev.x, 0, next.z))))) break;
                // Straddling positions are clear but can't hold the vehicle: step over them.
                if (Inside(w.LocalCell(next))) nodes.Add(w.LocalCell(next));
                prev = next;
            }
            if (nodes.Count == 1) return false;
            var job = JobMaker.MakeJob(JobDefOf.Goto, nodes[^1]);
            segments.Remove(job);
            segments.Add(job, new Segment(job.loadID, vehicle.Map.uniqueID, nodes));
            __result = vehicle.jobs.TryTakeOrderedJob(job, JobTag.Misc, false);
            if (!__result) segments.Remove(job);
            return false;
        }

        static void Begin(Pawn ___vehicle, LocalTargetInfo dest, ref bool ignoreReachability, out List<IntVec3> __state)
        {
            __state = null;
            if (___vehicle.CurJob is Job job && segments.TryGetValue(job, out var segment))
            {
                segments.Remove(job);
                if (job.loadID != segment.JobId || ___vehicle.Map?.uniqueID != segment.MapId ||
                    segment.Nodes[0] != ___vehicle.Position || segment.Nodes[^1] != dest.Cell) return;
                __state = segment.Nodes;
                ignoreReachability = true;
            }
        }

        static void UseSegment(object __instance, List<IntVec3> __state)
        {
            if (__state == null || !(bool)moving.Invoke(__instance, null) || pathField.GetValue(__instance) != null) return;
            var path = Activator.CreateInstance(pathType);
            for (int i = __state.Count - 1; i >= 0; i--) add.Invoke(path, new object[] { __state[i] });
            init.Invoke(path, new object[] { false });
            pathField.SetValue(__instance, path);
            lastTarget.SetValue(__instance, __state[^1]);
            costs.Invoke(__instance, null);
            accelerate.Invoke(controller.GetValue(__instance), new[] { path, normal, fast });
        }
    }
}
