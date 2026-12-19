using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        public static IEnumerable<Func<bool>> Endgame()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            var map = Find.CurrentMap;
            if (!SelfTest.Check(Windows.IsWindow(map) && Cylinder.On(map), "endgame: starting on an Open World window")) yield break;
            var window = map.GetComponent<Window>();
            var ticks = Find.TickManager;
            ticks.CurTimeSpeed = TimeSpeed.Paused;
            window.AutoMove = false;
            var builder = map.mapPawns.FreeColonistsSpawned.FirstOrDefault();
            if (!SelfTest.Check(builder != null, "endgame: colony has a ship builder")) yield break;

            // An open pad near the colony makes placement independent of the generated terrain.
            var origin = window.StartCell + new IntVec3(16, 0, 0);
            var pad = new CellRect(origin.x - 4, origin.z - 5, 14, 16);
            if (!SelfTest.Check(pad.Cells.All(c => c.InBounds(map) && !c.GetThingList(map).Any(t => t is Pawn)),
                "endgame: the ship pad is in bounds and clear of pawns")) yield break;
            foreach (var thing in pad.Cells.SelectMany(c => c.GetThingList(map)).Distinct().ToList())
            {
                if (thing.def.destroyable) thing.Destroy(DestroyMode.Vanish);
                else thing.DeSpawn();
            }
            foreach (var cell in pad)
            {
                map.terrainGrid.SetTerrain(cell, TerrainDefOf.Concrete);
                map.roofGrid.SetRoof(cell, null);
                map.fogGrid.Unfog(cell);
            }

            // Offsets are the southwest corner of each north-facing footprint. The casket's head meets the beam.
            var layout = new[]
            {
                (ThingDefOf.Ship_Beam, 0, 0),
                (ThingDefOf.Ship_CryptosleepCasket, 0, 6),
                (ThingDefOf.Ship_Reactor, 2, 0),
                (ThingDefOf.Ship_ComputerCore, 2, 7),
                (ThingDefOf.Ship_SensorCluster, 4, 7),
                (ThingDefOf.Ship_Engine, -3, 0),
                (ThingDefOf.Ship_Engine, -3, 4),
                (ThingDefOf.Ship_Engine, 2, -4)
            };
            var ship = new List<Building>();
            foreach (var (def, x, z) in layout)
            {
                var footprint = GenAdj.OccupiedRect(IntVec3.Zero, Rot4.North, def.Size);
                var cell = origin + new IntVec3(x - footprint.minX, 0, z - footprint.minZ);
                var report = GenConstruct.CanPlaceBlueprintAt(def, cell, Rot4.North, map);
                if (!SelfTest.Check(report.Accepted, $"endgame: can place {def.defName} at {cell} ({report.Reason})")) yield break;
                var blueprint = GenConstruct.PlaceBlueprintForBuild(def, cell, map, Rot4.North, Faction.OfPlayer, null);
                if (!SelfTest.Check(blueprint.TryReplaceWithSolidThing(builder, out var solid, out _) && solid is Frame,
                    $"endgame: {def.defName} blueprint became a frame")) yield break;
                var frame = (Frame)solid;
                // Supply materials and finish work directly so the scenario does not depend on hauling or research.
                foreach (var cost in frame.TotalMaterialCost())
                {
                    for (int remaining = cost.count; remaining > 0;)
                    {
                        var material = ThingMaker.MakeThing(cost.thingDef);
                        material.stackCount = Math.Min(remaining, cost.thingDef.stackLimit);
                        remaining -= material.stackCount;
                        frame.resourceContainer.TryAdd(material);
                    }
                }
                if (!SelfTest.Check(frame.IsCompleted(), $"endgame: {def.defName} frame has its materials")) yield break;
                frame.CompleteConstruction(builder);
                var building = cell.GetEdifice(map);
                if (!SelfTest.Check(frame.Destroyed && building?.def == def && building.Faction == Faction.OfPlayer,
                    $"endgame: completed {def.defName} on the window")) yield break;
                ship.Add(building);
            }

            var core = ship.OfType<Building_ShipComputerCore>().Single();
            var pod = ship.OfType<Building_CryptosleepCasket>().Single();
            var reactor = ship.Single(b => b.def == ThingDefOf.Ship_Reactor).GetComp<CompHibernatable>();
            var beacon = reactor.Props.incidentTargetWhileStarting;
            var storyteller = Find.Storyteller;
            var raidSource = storyteller.storytellerComps.OfType<StorytellerComp_ThreatsGenerator>()
                .SingleOrDefault(comp => comp.props.allowedTargetTags?.Contains(beacon) == true);
            if (!SelfTest.Check(beacon != null && raidSource != null && !map.IncidentTargetTags().Contains(beacon)
                && reactor.State == HibernatableStateDefOf.Hibernating
                && ShipUtility.ShipBuildingsAttachedTo(core).ToHashSet().SetEquals(ship)
                && ShipUtility.LaunchFailReasons(core).Any(),
                "endgame: all ship parts are attached, the reactor is hibernating and launch is blocked")) yield break;
            foreach (var wait in Screenshot("endgame_ship", origin, 28f)) yield return wait;
            ticks.CurTimeSpeed = TimeSpeed.Paused;
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();

            ShipUtility.StartupHibernatingParts(core);
            int start = ticks.TicksGame;
            int startupEnd = Mathf.RoundToInt(start + reactor.Props.startupDays * GenDate.TicksPerDay);
            if (!SelfTest.Check(reactor.State == HibernatableStateDefOf.Starting && map.IncidentTargetTags().Contains(beacon)
                && ShipUtility.LaunchFailReasons(core).Any(),
                "endgame: startup added the raid beacon and kept launch blocked")) yield break;

            // Sample the real storyteller component at its normal intervals without simulating 15 days of colony life.
            var targets = new List<IIncidentTarget> { map };
            int raids = 0;
            for (int tick = (start / Storyteller.CheckInterval + 1) * Storyteller.CheckInterval;
                tick <= startupEnd && raids < 2; tick += Storyteller.CheckInterval)
            {
                ticks.DebugSetTicksGame(tick);
                foreach (var raid in storyteller.MakeIncidentsForInterval(raidSource, targets)
                    .Where(i => i.def == IncidentDefOf.RaidEnemy && i.parms.target == map))
                {
                    var before = map.mapPawns.AllPawnsSpawned.ToHashSet();
                    raid.parms.raidArrivalMode = PawnsArrivalModeDefOf.EdgeWalkIn;
                    raid.parms.raidStrategy = RaidStrategyDefOf.ImmediateAttack;
                    bool fired = storyteller.TryFire(raid);
                    var enemies = map.mapPawns.AllPawnsSpawned
                        .Where(p => !before.Contains(p) && p.Faction?.HostileTo(Faction.OfPlayer) == true).ToList();
                    if (!SelfTest.Check(fired && enemies.Count > 0 && reactor.State == HibernatableStateDefOf.Starting,
                        $"endgame: startup raid {raids + 1} fired at tick {tick} and spawned {enemies.Count} hostiles on the window")) yield break;
                    // A second wave and the launch must be reproducible regardless of colony combat outcomes.
                    foreach (var enemy in enemies) enemy.Destroy(DestroyMode.Vanish);
                    raids++;
                    break;
                }
            }
            if (!SelfTest.Check(raids == 2, "endgame: two Cassandra raids fired during reactor startup")) yield break;

            builder.DeSpawn();
            if (!SelfTest.Check(pod.TryAcceptThing(builder) && pod.ContainedThing == builder
                && ShipUtility.LaunchFailReasons(core).Any(),
                "endgame: colonist boarded and the starting reactor still blocks launch")) yield break;
            ticks.DebugSetTicksGame(startupEnd);
            ticks.CurTimeSpeed = TimeSpeed.Normal;
            yield return () => reactor.Running || ticks.TicksGame >= startupEnd + 120;
            ticks.CurTimeSpeed = TimeSpeed.Paused;
            var blockers = ShipUtility.LaunchFailReasons(core).ToList();
            if (!SelfTest.Check(reactor.Running && !map.IncidentTargetTags().Contains(beacon) && blockers.Count == 0,
                $"endgame: reactor finished startup, removed its raid beacon and cleared launch checks ({string.Join(", ", blockers)})")) yield break;

            var launch = core.GetGizmos().OfType<Command_Action>()
                .FirstOrDefault(command => command.defaultLabel == "CommandShipLaunch".Translate().ToString());
            if (!SelfTest.Check(launch != null && !launch.Disabled, "endgame: vanilla launch command enabled")) yield break;
            int launched = Find.StoryWatcher.statsRecord.colonistsLaunched;
            launch.action();
            if (!SelfTest.Check(ShipCountdown.CountingDown, "endgame: vanilla launch countdown started")) yield break;
            yield return () => ship.All(part => part.Destroyed) || !ShipCountdown.CountingDown;
            SelfTest.Check(ship.All(part => part.Destroyed) && Find.StoryWatcher.statsRecord.colonistsLaunched == launched + 1
                && Find.WindowStack.Windows.OfType<Screen_Credits>().Any(credits => credits.wonGame),
                "endgame: launch removed the ship, recorded one colonist launched and opened victory credits");
            yield return Seconds(3.5f); // Let the white launch fade clear before capturing the credits.
            ScreenshotTaker.TakeNonSteamShot("owtest_endgame_credits");
            yield return Frames(20);
        }
    }
}
