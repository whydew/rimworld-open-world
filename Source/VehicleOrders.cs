using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    /// <summary>
    /// Move orders for Vehicle Framework vehicles. Its pathfinder sees a plain rectangle, but a window's map edge lies
    /// inside the visible world, and the wrap edge inside the map joins chunks that are far apart. So an order across
    /// the map edge becomes legs: drive to the edge, cross it with <see cref="VehicleSteering"/>, drive on. The
    /// pathfinder itself never steps over the wrap edge.
    /// </summary>
    static class VehicleOrders
    {
        static Type systemType, vehicleType;
        static PropertyInfo dataFor, reachability;
        static MethodInfo canReach, blocking;

        internal static bool TryInstall(Harmony harmony, Type vehicle)
        {
            vehicleType = vehicle;
            systemType = AccessTools.TypeByName("Vehicles.VehiclePathingSystem");
            var defType = AccessTools.TypeByName("Vehicles.VehicleDef");
            if (systemType == null || defType == null) return false;
            dataFor = systemType.GetProperty("Item", new[] { defType });
            reachability = dataFor?.PropertyType.GetProperty("VehicleReachability");
            canReach = AccessTools.Method(reachability?.PropertyType, "CanReachVehicle",
                new[] { typeof(IntVec3), typeof(LocalTargetInfo), typeof(PathEndMode), typeof(TraverseMode), typeof(Danger) });
            var reach = AccessTools.Method(AccessTools.TypeByName("Vehicles.VehicleReachabilityUtility"), "CanReachVehicle");
            var order = AccessTools.Method(AccessTools.TypeByName("Vehicles.FloatMenuOptionProvider_OrderVehicle"), "PawnGotoAction");
            var find = AccessTools.TypeByName("Vehicles.VehiclePathFinder")?.GetMethods()
                .SingleOrDefault(m => m.Name == "FindPath" && m.GetParameters().Length == 3);
            var claim = AccessTools.TypeByName("Vehicles.VehiclePositionManager")?.GetMethods()
                .SingleOrDefault(m => m.Name == "ClaimPosition" && m.GetParameters() is { Length: 3 } p && p[2].ParameterType.Name == "Rot8");
            blocking = AccessTools.Method(AccessTools.TypeByName("Vehicles.PathingHelper"), "AnyVehicleBlockingPathAt");
            if (canReach == null || reach == null || order == null || find == null || claim == null || blocking == null) return false;
            HarmonyMethod Patch(string name) => new HarmonyMethod(typeof(VehicleOrders), name);
            harmony.Patch(reach, postfix: Patch(nameof(ReachAcross)));
            // Before Vehicle Physics' Multiplayer order, which would skip this one.
            harmony.Patch(order, prefix: new HarmonyMethod(typeof(VehicleOrders), nameof(OrderAcross)) { priority = Priority.High });
            harmony.Patch(find, prefix: Patch(nameof(BeginSearch)), finalizer: Patch(nameof(EndSearch)), transpiler: Patch(nameof(StopAtWrapEdge)));
            harmony.Patch(claim, transpiler: Patch(nameof(ClaimInside)));
            return true;
        }

        // ---- claims. Turning beside the map edge, a vehicle claims its diagonal footprint, which can reach outside the
        // map. Vehicle Framework doesn't check and would write outside its native grid.

        internal static int ClaimsOutside;

        static bool TryClaim<T>(ConcurrentDictionary<IntVec3, T> cells, IntVec3 cell, T vehicle, Map map)
        {
            if (cell.InBounds(map)) return cells.TryAdd(cell, vehicle);
            ClaimsOutside++;
            return false;
        }

        static IEnumerable<CodeInstruction> ClaimInside(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            int found = 0;
            foreach (var ins in instructions)
            {
                if (ins.operand is MethodInfo { Name: "TryAdd" })
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(ins);
                    yield return new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(original.DeclaringType, "map"));
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(VehicleOrders), nameof(TryClaim)).MakeGenericMethod(vehicleType));
                    found++;
                }
                else yield return ins;
            }
            if (found != 1) Log.Error($"[OpenWorld] Vehicle claim transpiler expected 1 call, found {found}");
        }

        // ---- the wrap edge. Searches run on worker threads.

        [ThreadStatic] static int east, north, size;
        [ThreadStatic] static IntVec3 from;
        [ThreadStatic] static bool crosses;

        static void BeginSearch(Map ___map)
        {
            crosses = false;
            size = 0;
            if (CylinderRender.ActiveWindow(___map) is not { Fixed: false } w) return;
            (east, north, size) = (w.EastEdge, w.NorthEdge, w.Size);
        }

        static void EndSearch() => size = 0;

        static IntVec3 NoteFrom(IntVec3 cell) => from = cell;

        static IntVec3 NoteTo(IntVec3 cell)
        {
            crosses = size > 0 && (Cylinder.CrossesAxis(from.x, cell.x - from.x, east, size) ||
                Cylinder.CrossesAxis(from.z, cell.z - from.z, north, size));
            return cell;
        }

        static bool Allow(bool drivable) => drivable && !crosses;

        static IEnumerable<CodeInstruction> StopAtWrapEdge(IEnumerable<CodeInstruction> instructions)
        {
            CodeInstruction Call(string name) => new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(VehicleOrders), name));
            int found = 0;
            foreach (var ins in instructions)
            {
                string called = ins.operand is MethodInfo m ? m.Name : null;
                if (called == "DirectionFromCells") { yield return Call(nameof(NoteTo)).MoveLabelsFrom(ins); found++; }
                yield return ins;
                if (called == nameof(CellIndices.IndexToCell)) { yield return Call(nameof(NoteFrom)); found++; }
                // A breaching vehicle may go through what it can't drive over, if it can destroy it.
                else if (called is "DrivableFast" or "IsDestroyable") { yield return Call(nameof(Allow)); found++; }
            }
            if (found != 4) Log.Error($"[OpenWorld] Vehicle pathfinder transpiler expected 4 calls, found {found}");
        }

        // ---- orders across the map edge

        // Per destination, and per vehicle and frame: an order tries many cells around an unreachable target.
        const int MaxTried = 40, MaxFailed = 200;
        static int cacheFrame = -1, failed;
        static Pawn cacheVehicle;
        static readonly Dictionary<(bool x, int sign, int along), (IntVec3 near, IntVec3 far)?> crossings = new();

        static void ReachAcross(Pawn vehicle, LocalTargetInfo dest, ref bool __result)
        {
            // Path requests validate on worker threads, where the regions' own answer has to do.
            if (!UnityData.IsInMainThread || !vehicle.Spawned || CylinderRender.ActiveWindow(vehicle.Map) is not { Fixed: false } w || !dest.Cell.InBounds(w.map)) return;
            // The regions still join over the wrap edge, so an answer about the far side needs a real route.
            // Only the player's orders are split into legs, so other factions shouldn't pick a target over there.
            if (Across(w, vehicle.Position, dest.Cell) != (0, 0))
                __result = vehicle.Faction == Faction.OfPlayer && Route(vehicle, w, vehicle.Position, dest.Cell) != null;
        }

        static bool OrderAcross(Pawn vehicle, IntVec3 gotoLoc)
        {
            if (CylinderRender.ActiveWindow(vehicle.Map) is not { Fixed: false } w) return true;
            // A queued order continues from where the orders before it end.
            var start = KeyBindingDefOf.QueueOrder.IsDownEvent && vehicle.CurJobDef == JobDefOf.Goto
                ? vehicle.jobs.jobQueue.LastOrDefault(q => q.job.def == JobDefOf.Goto)?.job.targetA.Cell ?? vehicle.CurJob.targetA.Cell
                : vehicle.Position;
            if (Across(w, start, gotoLoc) == (0, 0)) return true;
            var route = Route(vehicle, w, start, gotoLoc);
            if (route == null) return false;
            bool queue = KeyBindingDefOf.QueueOrder.IsDownEvent;
            // Repeating the current job's target keeps that job and the old queue, so later legs would pile up.
            if (!queue) vehicle.jobs.ClearQueuedJobs();
            bool Drive(IntVec3 to)
            {
                if (to == start) return true;
                bool taken = vehicle.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, to), JobTag.Misc, queue);
                queue = true;
                start = to;
                return taken;
            }
            foreach (var (near, far) in route)
            {
                if (!Drive(near) || !VehicleSteering.Take(vehicle, new List<IntVec3> { near, far }, queue)) return false;
                queue = true;
                start = far;
            }
            if (Drive(gotoLoc)) FleckMaker.Static(gotoLoc, w.map, FleckDefOf.FeedbackGoto);
            return false;
        }

        /// <summary>The direction to cross the map edge in, per axis, on the way between two cells. 0 when it isn't between them.</summary>
        static (int x, int z) Across(Window w, IntVec3 a, IntVec3 b)
        {
            var d = w.GlobalCell(b) - w.GlobalCell(a);
            return (d.x == b.x - a.x ? 0 : Math.Sign(d.x), d.z == b.z - a.z ? 0 : Math.Sign(d.z));
        }

        /// <summary>The map edge crossings on the way, or null when there is no way. Empty when the edge isn't in between.</summary>
        static List<(IntVec3 near, IntVec3 far)> Route(Pawn vehicle, Window w, IntVec3 start, IntVec3 dest)
        {
            if (cacheFrame != Time.frameCount || cacheVehicle != vehicle)
            {
                crossings.Clear();
                failed = 0;
                cacheFrame = Time.frameCount;
                cacheVehicle = vehicle;
            }
            var system = w.map.components.FirstOrDefault(c => systemType.IsInstanceOfType(c));
            if (system == null) return null;
            var reach = reachability.GetValue(dataFor.GetValue(system, new object[] { vehicle.def }));
            return Route(vehicle, w, reach, start, dest);
        }

        static List<(IntVec3 near, IntVec3 far)> Route(Pawn vehicle, Window w, object reach, IntVec3 start, IntVec3 dest)
        {
            bool Reach(IntVec3 a, IntVec3 b) => a == b ||
                (bool)canReach.Invoke(reach, new object[] { a, (LocalTargetInfo)b, PathEndMode.OnCell, TraverseMode.ByPawn, Danger.Deadly });
            var (dx, dz) = Across(w, start, dest);
            // Searched from the destination, which is quick when it's a closed-off pocket.
            if (dx == 0 && dz == 0) return Reach(dest, start) ? new List<(IntVec3, IntVec3)>() : null;
            IntVec3 from = w.GlobalCell(start), to = w.GlobalCell(dest);
            foreach (bool x in new[] { true, false })
            {
                int sign = x ? dx : dz, tried = 0;
                if (sign == 0) continue;
                // Try crossings near the straight line first.
                var candidates = new List<(float cost, (IntVec3 near, IntVec3 far) crossing)>();
                for (int along = 0; along < w.Size; along++)
                {
                    if (!crossings.TryGetValue((x, sign, along), out var crossing))
                        crossings[(x, sign, along)] = crossing = Crossing(vehicle, w, x, sign, along);
                    if (crossing is not { } found) continue;
                    if (Across(w, start, found.near) != (0, 0)) continue;
                    var near = w.GlobalCell(found.near);
                    candidates.Add(((near - from).LengthHorizontal + (to - near).LengthHorizontal, found));
                }
                foreach (var (_, crossing) in candidates.OrderBy(c => c.cost))
                {
                    if (!Reach(start, crossing.near)) continue;
                    if (++tried > MaxTried || failed >= MaxFailed) break;
                    var rest = Route(vehicle, w, reach, crossing.far, dest);
                    if (rest == null) { failed++; continue; }
                    rest.Insert(0, crossing);
                    return rest;
                }
            }
            return null;
        }

        static bool Parked(Pawn vehicle, IntVec3 at)
        {
            foreach (var cell in GenAdj.OccupiedRect(at, Rot4.North, vehicle.def.size))
                if (cell.InBounds(vehicle.Map) && blocking.Invoke(null, new object[] { cell, vehicle }) != null) return true;
            return false;
        }

        /// <summary>The last cell before the map edge and the first one after it that hold the whole vehicle, if the lane is clear.</summary>
        static (IntVec3 near, IntVec3 far)? Crossing(Pawn vehicle, Window w, bool x, int sign, int along)
        {
            int length = Math.Max(vehicle.def.size.x, vehicle.def.size.z);
            int across = sign > 0 ? w.Size - 1 - length : length;
            var start = x ? new IntVec3(across, 0, along) : new IntVec3(along, 0, across);
            var nodes = VehicleSteering.Straight(vehicle, w, start, (x ? Vector3.right : Vector3.forward) * sign, 2 * length + 2);
            for (int i = 2; i < nodes.Count; i++)
                if (Across(w, nodes[i - 1], nodes[i]) != (0, 0))
                    return Parked(vehicle, nodes[i - 1]) || Parked(vehicle, nodes[i]) ? null : (nodes[i - 1], nodes[i]);
            return null;
        }
    }
}
