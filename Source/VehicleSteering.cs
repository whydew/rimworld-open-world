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
    // local grid. Supply a checked straight segment only to cross that edge, for
    // manual steering here and for move orders in VehicleOrders. Its follower
    // still owns timing, fuel and collisions.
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

        static bool ready;

        internal static void Install(Harmony harmony)
        {
            if (!ModsConfig.IsActive("smashphil.vehicleframework")) return;
            ready = TryInstall(harmony);
            if (!ready || !VehicleOrders.TryInstall(harmony, vehicleType))
                Log.Warning("[OpenWorld] Unsupported Vehicle Framework API. Vehicles can't cross the map edge.");
            else VehiclePhysicsCompat.Install(harmony);
        }

        /// <summary>Perspective Shift's manual driving. Call after <see cref="Install"/>.</summary>
        internal static void InstallControls(Harmony harmony, Type control)
        {
            if (control == null || !ready) return;
            var order = AccessTools.Method(control, "TryOrderAlong");
            if (order != null) harmony.Patch(order, prefix: new HarmonyMethod(typeof(VehicleSteering), nameof(Order)));
        }

        static bool TryInstall(Harmony harmony)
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
            if (pather == null || nextCell == null || moving == null || movedPercent == null ||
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
            var nodes = Straight(vehicle, w, start, heading, LookAhead);
            __result = nodes.Count > 1 && Take(vehicle, nodes, false);
            return false;
        }

        /// <summary>Orders the vehicle along <paramref name="nodes"/>, which start at the cell it will stand on.</summary>
        internal static bool Take(Pawn vehicle, List<IntVec3> nodes, bool queue)
        {
            var job = JobMaker.MakeJob(JobDefOf.Goto, nodes[^1]);
            segments.Remove(job);
            segments.Add(job, new Segment(job.loadID, vehicle.Map.uniqueID, nodes));
            bool taken = vehicle.jobs.TryTakeOrderedJob(job, JobTag.Misc, queue);
            if (!taken) segments.Remove(job);
            return taken;
        }

        /// <summary>The clear cells from <paramref name="start"/> along <paramref name="heading"/>, across the map edge but never the wrap edge.</summary>
        internal static List<IntVec3> Straight(Pawn vehicle, Window w, IntVec3 start, Vector3 heading, int steps)
        {
            var origin = w.GlobalCell(start);
            var nodes = new List<IntVec3> { start };
            // Vehicle Framework takes the footprint's rotation from each step's sign, and some
            // of its checks use the unwrapped step, so accept any rotation the heading allows.
            var rotations = new List<Rot4>();
            if (Mathf.Abs(heading.x) * steps >= 0.5f) rotations.AddRange(new[] { Rot4.East, Rot4.West });
            if (Mathf.Abs(heading.z) * steps >= 0.5f) rotations.AddRange(new[] { Rot4.North, Rot4.South });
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
            for (int i = 1; i <= steps; i++)
            {
                var next = origin + new IntVec3(Mathf.RoundToInt(heading.x * i), 0, Mathf.RoundToInt(heading.z * i));
                if (next == prev) continue;
                if (!Clear(next) || (next.x != prev.x && next.z != prev.z &&
                    (!Clear(new IntVec3(next.x, 0, prev.z)) || !Clear(new IntVec3(prev.x, 0, next.z))))) break;
                // Straddling positions are clear but can't hold the vehicle: step over them.
                if (Inside(w.LocalCell(next))) nodes.Add(w.LocalCell(next));
                prev = next;
            }
            return nodes;
        }

        static void Begin(Pawn ___vehicle, LocalTargetInfo dest, ref bool ignoreReachability, out List<IntVec3> __state)
        {
            __state = null;
            if (___vehicle.CurJob is Job job && segments.TryGetValue(job, out var segment))
            {
                segments.Remove(job);
                if (job.loadID != segment.JobId || ___vehicle.Map?.uniqueID != segment.MapId ||
                    segment.Nodes[0] != ___vehicle.Position || segment.Nodes[^1] != dest.Cell) return;
                // A queued crossing was planned before the drive to the edge; its far side may have changed since.
                if (CylinderRender.ActiveWindow(___vehicle.Map) is not { Fixed: false } w || !CrossingClear(___vehicle, w, segment.Nodes)) return;
                __state = segment.Nodes;
                ignoreReachability = true;
            }
            // After loading a save, a crossing is just a job to the far side.
            else if (CylinderRender.ActiveWindow(___vehicle.Map) is { Fixed: false } w && dest.Cell.InBounds(w.map) &&
                Lane(___vehicle, w, dest.Cell) is { } lane)
            {
                __state = lane;
                ignoreReachability = true;
            }
        }

        /// <summary>The single step over the map edge from where the vehicle stands to <paramref name="dest"/>, or null.</summary>
        static List<IntVec3> Lane(Pawn vehicle, Window w, IntVec3 dest)
        {
            var start = vehicle.Position;
            var d = w.GlobalCell(dest) - w.GlobalCell(start);
            int steps = Math.Abs(d.x + d.z);
            if (d == dest - start || (d.x != 0 && d.z != 0) || steps > MaxStep(vehicle)) return null;
            var nodes = Straight(vehicle, w, start, new Vector3(Math.Sign(d.x), 0, Math.Sign(d.z)), steps);
            return nodes.Count == 2 && nodes[1] == dest ? nodes : null;
        }

        /// <summary>The longest step over the map edge: from the last cell that holds the vehicle to the first one that does.</summary>
        static int MaxStep(Pawn vehicle) => Math.Max(vehicle.def.size.x, vehicle.def.size.z) + 1;

        internal static void ForgetSegments() => segments.Clear();

        static bool CrossingClear(Pawn vehicle, Window w, List<IntVec3> nodes)
        {
            for (int i = 1; i < nodes.Count; i++)
            {
                var c = w.GlobalCell(nodes[i]);
                // If the wrap edge has moved here since, these cells are no longer neighbours.
                var d = c - w.GlobalCell(nodes[i - 1]);
                if (Math.Max(Math.Abs(d.x), Math.Abs(d.z)) > MaxStep(vehicle)) return false;
                int x = GlobalGrid.FloorDiv(c.x, GlobalGrid.ChunkSize), z = GlobalGrid.FloorDiv(c.z, GlobalGrid.ChunkSize);
                if (!w.Owns(x, z) || w.Pending.Contains(w.SlotIndex(x, z)) ||
                    !(bool)standable.Invoke(null, new object[] { nodes[i], vehicle, w.map })) return false;
            }
            return true;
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
