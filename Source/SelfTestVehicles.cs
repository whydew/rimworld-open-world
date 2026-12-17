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
