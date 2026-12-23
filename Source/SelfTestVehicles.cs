using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    /// <summary>
    /// Vehicle Framework keeps its own path and region grids, partly rebuilt on a worker thread. Recycling
    /// rewrites whole slots, so after every recycle those grids must still match the map and answer queries.
    /// Reached only through reflection, so Open World never depends on Vehicle Framework.
    /// </summary>
    public static partial class SelfTestScripts
    {
        sealed class VehicleApi
        {
            public MethodInfo Spawn, CanReach, NearestStandable;
            public MapComponent Pathing;
            public PropertyInfo PathDataFor;
            public object PathData(Def def) => PathDataFor.GetValue(Pathing, new object[] { def });
        }

        public static IEnumerable<Func<bool>> Vehicles()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            var map = Find.CurrentMap; var window = map.GetComponent<Window>();
            window.AutoMove = false;
            Windows.AutoSplit = false;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            // Drafted colonists stand still, so none walks onto the next wrap edge and blocks a recycle.
            foreach (var p in window.Group) p.drafter.Drafted = true;
            if (!SelfTest.Check(ModsConfig.IsActive("smashphil.vehicleframework") && ModsConfig.IsActive("oskarpotocki.vanillavehiclesexpanded"),
                "vehicles: Vehicle Framework and Vanilla Vehicles Expanded active")) yield break;
            var pathing = map.components.FirstOrDefault(c => c.GetType().FullName == "Vehicles.VehiclePathingSystem");
            var api = new VehicleApi
            {
                Spawn = AccessTools.Method(AccessTools.TypeByName("Vehicles.VehicleSpawner"), "SpawnVehicleRandomized"),
                CanReach = AccessTools.Method(AccessTools.TypeByName("Vehicles.VehicleReachabilityUtility"), "CanReachVehicle"),
                NearestStandable = AccessTools.Method(AccessTools.TypeByName("Vehicles.PathingHelper"), "TryFindNearestStandableCell"),
                Pathing = pathing,
                PathDataFor = pathing?.GetType().GetProperty("Item", new[] { AccessTools.TypeByName("Vehicles.VehicleDef") }),
            };
            // A 1x1 and a multi-cell vehicle: Vehicle Framework gives each footprint its own grids.
            var defs = new[] { "VVE_Dirtbike", "VVE_Prowler" }.Select(n => DefDatabase<ThingDef>.GetNamedSilentFail(n)).ToList();
            if (!SelfTest.Check(pathing != null && api.PathDataFor != null && api.Spawn != null && api.CanReach != null &&
                api.NearestStandable != null && defs.All(d => d != null), "vehicles: Vehicle Framework pathing API found")) yield break;

            var center = window.SlotRect(window.LiveX + window.LiveSlots / 2, window.LiveZ + window.LiveSlots / 2).CenterCell;
            var residents = defs.Select((d, i) => SpawnVehicle(api, d, CellFinder.StandableCellNear(center + new IntVec3(0, 0, 8 * i), map, 10), map)).ToList();
            if (!SelfTest.Check(residents.All(v => v != null), "vehicles: resident vehicles spawned with crews that can drive")) yield break;
            // A player vehicle's first spawn queues its grid build on Vehicle Framework's worker thread. Until
            // that build ends, any reachability query throws inside Vehicle Framework, on any map.
            Drain(api);
            SelfTest.Check(defs.All(d => GridsBuilt(api, d)), "vehicles: Vehicle Framework built both vehicles' grids");

            int errors = SelfTest.Errors;
            var directions = new[] { (-1, 0), (1, 0), (0, -1), (0, 1), (1, 0), (-1, 0) };
            for (int step = 0; step < directions.Length; step++)
            {
                var (dx, dz) = directions[step];
                string name = $"dx={dx} dz={dz}";
                int thrown = 0, stepErrors = SelfTest.Errors;
                var info = window.Recycle(dx, dz);
                if (!SelfTest.Check(info != null, $"vehicles: recycle {name}")) yield break;
                // Query every frame while slots unload and fill, aiming at the strip being replaced.
                yield return () =>
                {
                    var aim = info.Slots.Count > 0 ? info.Slots[info.Slots.Count / 2].CenterCell : center;
                    foreach (var v in residents) thrown += QueryVehicle(api, v, aim);
                    return !Loading.Busy;
                };
                // Spawn a vehicle inside the new strip and drive it 15 cells along it. Vehicle Framework can't path
                // across the physical map seam, so stay inside one slot.
                var slot = info.Slots[info.Slots.Count / 2];
                var present = new HashSet<Pawn>(map.mapPawns.AllPawnsSpawned);
                var fresh = SpawnVehicle(api, defs[step % defs.Count], CellFinder.StandableCellNear(slot.CenterCell, map, 10), map);
                foreach (var v in residents.Append(fresh)) thrown += QueryVehicle(api, v, slot.CenterCell);
                var args = new object[] { fresh, slot.CenterCell + (dx != 0 ? new IntVec3(0, 0, 15) : new IntVec3(15, 0, 0)), null, 10f };
                bool found = fresh != null && (bool)api.NearestStandable.Invoke(null, args);
                var start = fresh?.Position ?? IntVec3.Invalid;
                if (found)
                {
                    Traverse.Create(fresh).Field("ignition").Property("Drafted").SetValue(true);
                    fresh.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, (IntVec3)args[2]), JobTag.Misc);
                }
                // Vehicles accelerate slowly; give the order up to 600 ticks to move the vehicle.
                int until = Find.TickManager.TicksGame + 600;
                yield return Until(() => !found || fresh.Position != start || Find.TickManager.TicksGame >= until);
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                Drain(api);
                SelfTest.Check(found && fresh.Position != start && thrown == 0 && SelfTest.Errors == stepErrors,
                    $"vehicles: {name} {fresh?.def.defName} drives from {start} toward {(found ? args[2] : "nothing")} inside the new strip, now {fresh?.Position} (thrown={thrown}, errors={SelfTest.Errors - stepErrors})");
                foreach (var def in defs)
                {
                    int stale = StaleCosts(api, def, info.Slots);
                    SelfTest.Check(stale == 0, $"vehicles: {name} {def.defName} path costs match the new strip (stale={stale})");
                }
                // Only for 1x1: Vehicle Framework's incremental update leaves some multi-cell footprint cells without
                // a region after ordinary SetTerrain/GenSpawn/Destroy churn too, until its next full rebuild.
                int regionless = Regionless(api, defs[0], info.Slots);
                SelfTest.Check(regionless == 0, $"vehicles: {name} {defs[0].defName} every drivable cell of the new strip has a region (missing={regionless})");
                fresh?.Destroy(DestroyMode.Vanish);
                // A destroyed vehicle drops its generated crew, and colonists pin the chunks they stand in.
                foreach (var crew in map.mapPawns.AllPawnsSpawned.Where(p => !present.Contains(p)).ToList()) crew.Destroy(DestroyMode.Vanish);
            }
            SelfTest.Check(SelfTest.Errors == errors, $"vehicles: zero red errors across {directions.Length} recycles ({SelfTest.Errors - errors})");
        }

        /// <summary>Ordinary right-click move orders: over both map edges and their corner, and never over the wrap edge.</summary>
        public static IEnumerable<Func<bool>> VehicleOrdersAcrossEdges()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            var map = Find.CurrentMap; var w = map.GetComponent<Window>();
            w.AutoMove = false;
            Windows.AutoSplit = false;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            foreach (var p in w.Group) p.drafter.Drafted = true;
            // Move the wrap edges off the map edges, as walking does.
            if (w.EastEdge == w.Size - 1)
            {
                if (!SelfTest.Check(w.Recycle(-1, 0) != null, "vehicleorders: wrap edge moved off the x map edge")) yield break;
                yield return () => !Loading.Busy;
            }
            if (w.NorthEdge == w.Size - 1)
            {
                if (!SelfTest.Check(w.Recycle(0, -1) != null, "vehicleorders: wrap edge moved off the z map edge")) yield break;
                yield return () => !Loading.Busy;
            }
            var pathing = map.components.FirstOrDefault(c => c.GetType().FullName == "Vehicles.VehiclePathingSystem");
            var api = new VehicleApi
            {
                Spawn = AccessTools.Method(AccessTools.TypeByName("Vehicles.VehicleSpawner"), "SpawnVehicleRandomized"),
                NearestStandable = AccessTools.Method(AccessTools.TypeByName("Vehicles.PathingHelper"), "TryFindNearestStandableCell"),
                Pathing = pathing,
            };
            var order = AccessTools.Method(AccessTools.TypeByName("Vehicles.FloatMenuOptionProvider_OrderVehicle"), "PawnGotoAction");
            var rotType = AccessTools.TypeByName("SmashTools.Rot8") ?? order?.GetParameters()[3].ParameterType;
            var defs = new[] { "VVE_Dirtbike", "VVE_Prowler", "VVE_Bulldog" }.Select(n => DefDatabase<ThingDef>.GetNamedSilentFail(n)).ToList();
            if (!SelfTest.Check(pathing != null && api.Spawn != null && api.NearestStandable != null && order != null && defs.All(d => d != null),
                "vehicleorders: Vehicle Framework and Vanilla Vehicles Expanded active")) yield break;

            void Flatten(IntVec3 center, int radius)
            {
                for (int x = -radius; x <= radius; x++)
                    for (int z = -radius; z <= radius; z++)
                    {
                        var c = Cylinder.Wrap(center + new IntVec3(x, 0, z));
                        foreach (var t in c.GetThingList(map).Where(t => !(t is Pawn) && t.def.destroyable).ToList()) t.Destroy(DestroyMode.Vanish);
                        map.terrainGrid.SetTerrain(c, TerrainDefOf.Soil);
                        map.roofGrid.SetRoof(c, null);
                        map.fogGrid.Unfog(c);
                    }
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            }
            VehicleOrders.ClaimsOutside = 0;
            // The corner where both map edges meet, away from the wrap edges.
            Flatten(IntVec3.Zero, 34);
            var legs = new[] { ("x", new IntVec3(-25, 0, 12), new IntVec3(25, 0, 12)), ("z", new IntVec3(12, 0, 25), new IntVec3(12, 0, -25)),
                ("corner", new IntVec3(-22, 0, -22), new IntVec3(22, 0, 22)) };
            foreach (var def in defs)
                foreach (var (name, a, b) in legs)
                {
                    int errors = SelfTest.Errors;
                    var present = new HashSet<Pawn>(map.mapPawns.AllPawnsSpawned);
                    var v = SpawnVehicle(api, def, Cylinder.Wrap(a), map);
                    if (!SelfTest.Check(v != null, $"vehicleorders: {def.defName} {name} has a crew that can drive")) continue;
                    Drain(api);
                    Traverse.Create(v).Field("ignition").Property("Drafted").SetValue(true);
                    var click = Cylinder.Wrap(b);
                    var args = new object[] { v, click, null, -1f };
                    bool found = (bool)api.NearestStandable.Invoke(null, args);
                    var target = found ? (IntVec3)args[2] : IntVec3.Invalid;
                    SelfTest.Check(found, $"vehicleorders: {def.defName} {name} order to {click} accepted (target {target})");
                    int start = Find.TickManager.TicksGame;
                    int jumps = 0; var last = v.Position;
                    if (found)
                    {
                        order.Invoke(null, new[] { click, v, target, Activator.CreateInstance(rotType) });
                        yield return Until(() =>
                        {
                            if (!v.Spawned) return true;
                            if (Cylinder.CrossesWrapEdge(map, last, Cylinder.Sub(v.Position, last))) jumps++;
                            last = v.Position;
                            return v.Position == target || Find.TickManager.TicksGame - start > 5000;
                        });
                        Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                    }
                    SelfTest.Check(found && v.Spawned && v.Position == target && jumps == 0 && SelfTest.Errors == errors,
                        $"vehicleorders: {def.defName} {def.size.x}x{def.size.z} drives across the {name} map edge to {v.Position} " +
                        $"(target {target}, ticks={Find.TickManager.TicksGame - start}, wrap jumps={jumps}, errors={SelfTest.Errors - errors})");
                    if (name == "x" && def == defs[0])
                    {
                        // Walled in on the far side: the order is refused.
                        var ring = CellRect.CenteredOn(new IntVec3(27, 0, map.Size.z - 20), 5);
                        foreach (var c in ring.EdgeCells) GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite), c, map);
                        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); Drain(api);
                        var timer = System.Diagnostics.Stopwatch.StartNew();
                        bool walled = (bool)api.NearestStandable.Invoke(null, new object[] { v, ring.CenterCell, null, -1f });
                        SelfTest.Check(!walled, $"vehicleorders: a walled-in cell across the map edge is refused ({timer.Elapsed.TotalMilliseconds:F0} ms)");
                        foreach (var c in ring.EdgeCells) c.GetEdifice(map)?.Destroy(DestroyMode.Vanish);
                        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); Drain(api);
                    }
                    v.Destroy(DestroyMode.Vanish);
                    foreach (var crew in map.mapPawns.AllPawnsSpawned.Where(p => !present.Contains(p)).ToList()) crew.Destroy(DestroyMode.Vanish);
                    yield return Frames(2);
                }

            foreach (var name in new[] { "ordered twice", "after a load", "past a parked vehicle" })
            {
                int errors = SelfTest.Errors;
                var present = new HashSet<Pawn>(map.mapPawns.AllPawnsSpawned);
                var v = SpawnVehicle(api, defs[1], Cylinder.Wrap(new IntVec3(-20, 0, 12)), map);
                if (!SelfTest.Check(v != null, $"vehicleorders: {name}: has a crew that can drive")) continue;
                if (name == "past a parked vehicle") SpawnVehicle(api, defs[1], Cylinder.Wrap(new IntVec3(-3, 0, 12)), map);
                Drain(api);
                Traverse.Create(v).Field("ignition").Property("Drafted").SetValue(true);
                var target = new IntVec3(20, 0, 12);
                void Order() => order.Invoke(null, new[] { target, v, target, Activator.CreateInstance(rotType) });
                Order();
                int queued = v.jobs.jobQueue.Count, start = Find.TickManager.TicksGame;
                yield return Until(() => Find.TickManager.TicksGame - start > 30);
                if (name == "ordered twice")
                {
                    Order();
                    SelfTest.Check(queued > 0 && v.jobs.jobQueue.Count == queued, $"vehicleorders: ordering twice doesn't pile up legs ({queued}, then {v.jobs.jobQueue.Count})");
                }
                if (name == "after a load") VehicleSteering.ForgetSegments();
                yield return Until(() => v.Position == target || Find.TickManager.TicksGame - start > 5000);
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                SelfTest.Check(v.Position == target && SelfTest.Errors == errors,
                    $"vehicleorders: {name}: arrives at {v.Position} (target {target}, ticks={Find.TickManager.TicksGame - start}, errors={SelfTest.Errors - errors})");
                foreach (var p in map.mapPawns.AllPawnsSpawned.Where(p => !present.Contains(p)).ToList()) p.Destroy(DestroyMode.Vanish);
                yield return Frames(2);
            }

            // Without the guard each of these is a write outside Vehicle Framework's native grid.
            SelfTest.Check(VehicleOrders.ClaimsOutside > 0, $"vehicleorders: cells claimed outside the map were skipped ({VehicleOrders.ClaimsOutside})");

            // The wrap edge: neighbouring cells here are a whole window apart in the world.
            var edge = new IntVec3(w.EastEdge, 0, w.SlotRect(w.LiveX + w.LiveSlots / 2, w.LiveZ + w.LiveSlots / 2).CenterCell.z);
            Flatten(edge, 24);
            var rider = SpawnVehicle(api, defs[0], Cylinder.Wrap(edge + new IntVec3(-15, 0, 0)), map);
            if (!SelfTest.Check(rider != null, "vehicleorders: wrap edge rider can drive")) yield break;
            Drain(api);
            Traverse.Create(rider).Field("ignition").Property("Drafted").SetValue(true);
            var beyond = Cylinder.Wrap(edge + new IntVec3(15, 0, 0));
            if (ModsConfig.IsActive("ch4acko3.vehiclephysics"))
            {
                // Its own targeter would refuse a pose past the map edge.
                var controller = AccessTools.TypeByName("Vehicles.VehicleOrientationController");
                var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(AccessTools.TypeByName("Vehicles.VehiclePawn")));
                list.Add(rider);
                AccessTools.Method(controller, "StartOrienting").Invoke(null, new object[] { list, beyond, beyond });
                bool free = (bool)AccessTools.Field(AccessTools.TypeByName("CH4AcKO3.VehicleTurretStabilizer.VehicleOrderUI"), "freePoseActive").GetValue(null);
                AccessTools.Method(controller, "StopTargeting").Invoke(AccessTools.Property(controller, "Instance").GetValue(null), null);
                SelfTest.Check(!free, "vehicleorders: Vehicle Physics leaves orders in a window to Vehicle Framework's targeter");
            }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var beyondArgs = new object[] { rider, beyond, null, -1f };
            bool offered = (bool)api.NearestStandable.Invoke(null, beyondArgs);
            double planMs = watch.Elapsed.TotalMilliseconds;
            // Order it even if refused, as another mod's job might.
            if (offered) order.Invoke(null, new[] { beyond, rider, beyondArgs[2], Activator.CreateInstance(rotType) });
            else rider.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, beyond), JobTag.Misc);
            int began = Find.TickManager.TicksGame, crossed = 0; var at = rider.Position;
            yield return Until(() =>
            {
                if (!rider.Spawned) return true;
                if (Cylinder.CrossesWrapEdge(map, at, Cylinder.Sub(rider.Position, at))) crossed++;
                at = rider.Position;
                return Find.TickManager.TicksGame - began > 1200;
            });
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(rider.Spawned && crossed == 0, $"vehicleorders: never jumps over the wrap edge (offered={offered}, planMs={planMs:F0}, jumps={crossed}, now {at})");
        }

        static Pawn SpawnVehicle(VehicleApi api, ThingDef def, IntVec3 cell, Map map)
        {
            var present = new HashSet<Pawn>(map.mapPawns.AllPawnsSpawned);
            // The spawner generates a random crew, which sometimes can't drive.
            for (int tries = 0; tries < 5; tries++)
            {
                var v = (Pawn)api.Spawn.Invoke(null, new object[] { def, cell, map, Faction.OfPlayer, Rot4.East, true });
                if ((bool)Traverse.Create(v).Property("CanMoveFinal").GetValue()) return v;
                v.Destroy(DestroyMode.Vanish);
                foreach (var crew in map.mapPawns.AllPawnsSpawned.Where(p => !present.Contains(p)).ToList()) crew.Destroy(DestroyMode.Vanish);
            }
            return null;
        }

        // Runs both Vehicle Framework reachability entry points and returns how many threw.
        static int QueryVehicle(VehicleApi api, Pawn vehicle, IntVec3 target)
        {
            if (vehicle == null || !vehicle.Spawned) return 0;
            int thrown = 0;
            foreach (var (method, args) in new[]
            {
                (api.CanReach, new object[] { vehicle, new LocalTargetInfo(target), PathEndMode.OnCell, Danger.Deadly, TraverseMode.ByPawn }),
                (api.NearestStandable, new object[] { vehicle, target, null, -1f }),
            })
            {
                try { method.Invoke(null, args); }
                catch (TargetInvocationException ex) { thrown++; SelfTest.Info($"vehicles: {method.Name} for {vehicle.def.defName} at {vehicle.Position} threw {ex.InnerException}"); }
            }
            return thrown;
        }

        static object Prop(object o, string name) => Traverse.Create(o).Property(name).GetValue();

        static bool GridsBuilt(VehicleApi api, Def def)
        {
            var data = api.PathData(def);
            return !(bool)Prop(data, "Suspended") && (bool)Prop(Prop(data, "VehiclePathGrid"), "Enabled");
        }

        // Suspending Vehicle Framework's worker returns once it has run every queued action.
        static void Drain(VehicleApi api)
        {
            if (Traverse.Create(api.Pathing).Field("dedicatedThread").GetValue() is not object thread) return;
            Traverse.Create(thread).Method("Suspend").GetValue();
            Traverse.Create(thread).Method("Unsuspend").GetValue();
        }

        // Cells (and their neighbours) whose stored Vehicle Framework path cost differs from a fresh calculation.
        static int StaleCosts(VehicleApi api, Def def, List<CellRect> slots)
        {
            var grid = Prop(api.PathData(def), "VehiclePathGrid");
            var stored = AccessTools.Method(grid.GetType(), "PerceivedPathCostAt");
            var calculated = AccessTools.Method(grid.GetType(), "CalculatedCostAt");
            return slots.SelectMany(r => r.ExpandedBy(1).ClipInsideMap(Find.CurrentMap).Cells).Distinct()
                .Count(c => (int)stored.Invoke(grid, new object[] { c }) != (int)calculated.Invoke(grid, new object[] { c, null }));
        }

        // Cells Vehicle Framework's own region source puts in a region, but which have no valid region.
        static int Regionless(VehicleApi api, Def def, List<CellRect> slots)
        {
            var regions = Traverse.Create(Prop(api.PathData(def), "VehicleRegionGridManager")).Field("normal").GetValue();
            var source = Prop(regions, "Source");
            var expected = AccessTools.TypeByName("Vehicles.IRegionSource").GetMethod("ExpectedRegionType");
            var valid = AccessTools.Method(regions.GetType(), "GetValidRegionAt");
            // Querying with rebuild, as Vehicle Framework's own lookups do, first applies any pending dirty cells.
            return slots.SelectMany(r => r.Cells).Count(c =>
                (RegionType)expected.Invoke(source, new object[] { c, api.Pathing, def }) != RegionType.None &&
                valid.Invoke(regions, new object[] { c, true }) == null);
        }
    }
}
