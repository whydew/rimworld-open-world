using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using UnityEngine;
using OpenWorld.Perf;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        static Settlement market;
        static PlanetTile east, west;

        // A tile is one edge on the planet grid. Check the nearest settlement against
        // all factions, and require a passable three-step route to each destination.
        static Dictionary<PlanetTile, int> Neighborhood(PlanetTile start, bool land)
        {
            var distance = new Dictionary<PlanetTile, int> { [start] = 0 };
            var queue = new Queue<PlanetTile>();
            queue.Enqueue(start);
            var adjacent = new List<PlanetTile>();
            while (queue.TryDequeue(out var tile))
            {
                if (distance[tile] == 3) continue;
                adjacent.Clear();
                Find.WorldGrid.GetTileNeighbors(tile, adjacent);
                foreach (var next in adjacent)
                    if ((!land || !Find.World.Impassable(next)) && distance.TryAdd(next, distance[tile] + 1))
                        queue.Enqueue(next);
            }
            return distance;
        }

        public static void SelectExpedition()
        {
            var towns = Find.WorldObjects.Settlements.Where(s => s.Tile.Layer == Find.WorldGrid.Surface).OrderBy(s => s.Tile.tileId).ToList();
            var occupied = towns.Select(s => s.Tile).ToHashSet();
            foreach (var town in towns.Where(s => s.Faction != null && s.Faction != Faction.OfEmpire &&
                !s.Faction.HostileTo(Faction.OfPlayer) && s.CanTradeNow))
            foreach (var home in Neighborhood(town.Tile, true).Where(p => p.Value == 3).Select(p => p.Key).OrderBy(t => t.tileId))
            {
                var biome = Find.WorldGrid[home].PrimaryBiome.defName;
                if (biome != "TropicalRainforest" && biome != "TropicalSwamp") continue;
                var ring = Neighborhood(home, false);
                if (ring.Any(p => p.Value < 3 && occupied.Contains(p.Key)) || !TileFinder.IsValidTileForNewSettlement(home)) continue;
                var origin = GlobalGrid.Current.CellOfTile(home);
                Vector2 Offset(PlanetTile t) => GlobalGrid.Current.CellOfTile(t) - origin;
                if (Math.Abs(Offset(town.Tile).y) < 450) continue;
                var options = Neighborhood(home, true).Keys.Where(t => ring[t] == 3 && !occupied.Contains(t) &&
                    Math.Abs(Offset(t).y) < 250 && Math.Abs(Offset(t).x) < 1100).OrderBy(t => Offset(t).x).ToList();
                if (options.Count < 2 || Offset(options.First()).x > -500 || Offset(options.Last()).x < 500) continue;
                west = options.First();
                east = options.Last();
                market = town;
                Find.GameInitData.startingTile = home;
                SelfTest.Info($"expedition route seed={QuickStart.Seed} coverage=1 biome={biome} home={home.tileId} trade={town.Tile.tileId} east={east.tileId} west={west.tileId} size={QuickStart.Size}");
                return;
            }
            throw new InvalidOperationException("No jungle start with three valid routes");
        }

        static void BuildColony(Map map, IntVec3 center)
        {
            var defs = DefDatabase<ThingDef>.AllDefsListForReading.Where(d => d.category == ThingCategory.Building &&
                d.designationCategory != null && d.BuildableByPlayer).OrderByDescending(d => d.size.z).ThenBy(d => d.defName, StringComparer.Ordinal).ToList();
            var area = CellRect.CenteredOn(center, 55);
            var clear = area.Cells.SelectMany(c => c.GetThingList(map))
                .Where(t => t is Building || t is Plant).Distinct().ToList();
            BatchRemoval.Run(map, clear, () =>
            {
                foreach (var thing in clear) if (thing.Spawned) { if (thing.def.destroyable) thing.Destroy(DestroyMode.Vanish); else thing.DeSpawn(); }
            });
            foreach (var c in area)
            {
                map.roofGrid.SetRoof(c, null);
                map.terrainGrid.SetTerrain(c, TerrainDefOf.Soil);
                map.fogGrid.Unfog(c);
            }
            int x = -50, z = -49, height = 0;
            var buildings = new List<Thing>();
            foreach (var def in defs)
            {
                if (x + def.size.x > 50)
                {
                    x = -50;
                    z += height + 2;
                    if (z < 8 && z >= -24) z = 8; // Leave the quarry and departure lane clear.
                    height = 0;
                }
                if (z + def.size.z > 55) throw new InvalidOperationException("Colony layout overflow");
                var pos = center + new IntVec3(x + (def.size.x - 1) / 2, 0, z + (def.size.z - 1) / 2);
                if (def.building.isAttachment) GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), pos + IntVec3.North, map);
                var b = ThingMaker.MakeThing(def, GenStuff.DefaultStuffFor(def));
                if (def.CanHaveFaction) b.SetFaction(Faction.OfPlayer);
                GenSpawn.Spawn(b, pos, map, Rot4.North);
                buildings.Add(b);
                x += def.size.x + 2;
                height = Math.Max(height, def.size.z);
            }
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            var wealth = map.wealthWatcher;
            wealth.ForceRecount();
            int missing = Mathf.CeilToInt(50000 - wealth.WealthBuildings - wealth.WealthItems);
            for (int i = 0; missing > 0; i++)
            {
                var cash = ThingMaker.MakeThing(ThingDefOf.Silver);
                cash.stackCount = Math.Min(missing, cash.def.stackLimit);
                missing -= cash.stackCount;
                GenSpawn.Spawn(cash, center + new IntVec3(i % 40 - 20, 0, 3 + i / 40), map);
            }
            wealth.ForceRecount();
            SelfTest.Check(buildings.Count > 0 && buildings.All(b => b.Spawned) && wealth.WealthBuildings + wealth.WealthItems >= 50000,
                $"expedition colony structures={buildings.Count} buildings={wealth.WealthBuildings:F0} items={wealth.WealthItems:F0} total={wealth.WealthTotal:F0}");
        }

        // Installed only in the benchmark process. Leave mining damage to rocks enabled.
        static bool ProtectColonists(Pawn __instance) => __instance.Faction != Faction.OfPlayer || !__instance.IsColonist;

        static void CheckLocationCounts()
        {
            var objects = Find.WorldObjects;
            foreach (var layer in Find.WorldGrid.PlanetLayers.Values)
            {
                var tiles = layer.Tiles;
                void Compare(string name, Predicate<Tile> predicate)
                {
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    int expected = GenCollection.Count(tiles, predicate);
                    double full = timer.Elapsed.TotalMilliseconds;
                    timer.Restart();
                    int actual = LocationCounts.CountOccupied(tiles, predicate);
                    double occupied = timer.Elapsed.TotalMilliseconds;
                    SelfTest.Check(expected == actual, FormattableString.Invariant($"expedition locations layer={layer.LayerID} predicate={name} tiles={tiles.Count} expected={expected} actual={actual} fullMs={full:F2} occupiedMs={occupied:F3}"));
                }
                Compare("generated", t => objects.AnyGeneratedWorldLocationAt(t.tile));
                var example = objects.AllWorldObjects.FirstOrDefault(o => o.Tile.Valid && o.Tile.Layer == layer);
                if (example != null)
                    Compare(example.def.defName, t => objects.WorldObjectOfDefAt(example.def, t.tile) != null);
            }
        }

        public static IEnumerable<Func<bool>> Expedition()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            DebugSettings.godMode = true;
            DebugSettings.enablePlayerDamage = false;
            DebugSettings.enableRandomMentalStates = false;
            new Harmony("matt.openworld.expedition").Patch(AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.Kill)),
                prefix: new HarmonyMethod(typeof(SelfTestScripts), nameof(ProtectColonists)));
            Windows.AutoSplit = Windows.AutoMerge = true;
            var map = Find.CurrentMap;
            var w = map.GetComponent<Window>();
            var home = w.StartCell;
            var origin = w.GlobalCell(home);
            var tile = map.Tile;
            Rand.PushState(4071);
            var crew = map.mapPawns.FreeColonistsSpawned.ToList();
            try
            {
                BuildColony(map, home);
                while (crew.Count < 26)
                {
                    var p = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
                    if (p.Downed || p.WorkTypeIsDisabled(WorkTypeDefOf.Mining) || p.skills.GetSkill(SkillDefOf.Social).TotallyDisabled)
                    {
                        p.Destroy(DestroyMode.Vanish);
                        continue;
                    }
                    GenSpawn.Spawn(p, home, map);
                    crew.Add(p);
                }
            }
            finally { Rand.PopState(); }
            var miners = crew.Skip(6).ToList();
            var buyers = new List<Pawn> { crew[3], crew[0] };
            var scouts = new List<Pawn> { crew[1], crew[4] };
            var walkers = new List<Pawn> { crew[2], crew[5] };
            var rock = ThingDef.Named("MineableSteel");
            var targets = new Thing[20];
            int mined = 0;
            void Work()
            {
                for (int i = 0; i < miners.Count; i++)
                {
                    var p = miners[i];
                    if (!p.Spawned || p.CurJobDef == JobDefOf.Mine) continue;
                    if (targets[i]?.Spawned != true)
                    {
                        if (targets[i] != null) mined++;
                        var cell = home + new IntVec3(i * 3 - 30, 0, -12);
                        if (cell.GetFirstPawn(map) != null) continue;
                        targets[i] = GenSpawn.Spawn(rock, cell, map);
                    }
                    var job = JobMaker.MakeJob(JobDefOf.Mine, targets[i]);
                    job.ignoreDesignations = true;
                    job.playerForced = true;
                    p.jobs.StartJob(job, JobCondition.InterruptForced);
                }
            }
            foreach (var p in crew) p.drafter.Drafted = false;
            for (int i = 0; i < miners.Count; i++)
            {
                var p = miners[i];
                p.Position = home + new IntVec3(i * 3 - 30, 0, -11);
                p.Notify_Teleported();
                p.skills.GetSkill(SkillDefOf.Mining).Level = 10;
            }
            Work();
            map.wealthWatcher.ForceRecount();
            SelfTest.Info($"expedition workforce colonists={crew.Count} totalWealth={map.wealthWatcher.WealthTotal:F0} resolution={Screen.width}x{Screen.height}");
            foreach (var p in buyers)
            {
                var silver = ThingMaker.MakeThing(ThingDefOf.Silver);
                silver.stackCount = 500;
                p.inventory.innerContainer.TryAdd(silver);
            }
            int Count(ThingDef def) => buyers.SelectMany(p => p.inventory.innerContainer).Where(t => t.def == def).Sum(t => t.stackCount);
            if (!SelfTest.Check(Count(ThingDefOf.Silver) == 1000 && miners.Count == 20, "expedition: 20 miners and 1000 caravan silver")) yield break;
            var trade = OpenWorldCaravan.Create(buyers, Faction.OfPlayer, PlanetTile.Invalid);
            var scout = OpenWorldCaravan.Create(scouts, Faction.OfPlayer, PlanetTile.Invalid);
            trade.IgnoreNightRest = scout.IgnoreNightRest = true;
            trade.OrderToSettlement(market, CaravanArrivalKind.Trade);
            scout.OrderToTile(east);
            foreach (var p in walkers) p.drafter.Drafted = true;
            var footGoal = OpenWorldCaravan.CellOfTile(west);
            var scoutGoal = scout.TargetCell;
            var marketGoal = trade.TargetCell;
            w.WalkToGlobal(walkers, footGoal);

            var leads = new[] { miners[10], buyers[0], scouts[0], walkers[0] };
            var views = new[] { "home", "trade", "caravan", "foot" };
            int view = 0, peak = 1, lastWork = -100, lastWalk = -100;
            double switchAt = 7.5;
            bool purchased = false, returning = false;
            var meter = new ExpeditionMetrics();
            bool normalProbe = GenCommandLine.CommandLineArgPassed("openWorldNormalProbe");
            int normalStart = -1;
            int resumes = 0;
            void Resume(OpenWorldCaravan party)
            {
                // A temporarily blocked march (e.g. during a handover) stays
                // paused until the player toggles Resume. Keep the existing route.
                if (!party.HasOrder || !party.Paused || party.EventPaused) return;
                foreach (var p in party.Members) if (p.Drafted) p.drafter.Drafted = false;
                party.Paused = false;
                resumes++;
                if (resumes == 1 || resumes % 20 == 0)
                    SelfTest.Info($"expedition resume count={resumes} caravan={party.ID} reason={party.WaitReason}");
            }
            float DistanceFrom(Pawn p, IntVec3 dest) => p.Spawned ? p.Map.GetComponent<Window>().GlobalCell(p.Position).DistanceTo(dest) : float.PositiveInfinity;
            bool Near(Pawn p, IntVec3 dest) => DistanceFrom(p, dest) <= 30;
            string Distances(List<Pawn> pair, IntVec3 goal) =>
                string.Join("/", pair.Select(p => DistanceFrom(p, returning ? origin : goal).ToString("F0")));
            void Gather(List<Pawn> pair, IntVec3 goal)
            {
                foreach (var p in pair)
                {
                    if (!p.Drafted) p.drafter.Drafted = true;
                    if (!Near(p, goal) && !p.pather.Moving)
                        p.Map.GetComponent<Window>().WalkToGlobal(new[] { p }, goal);
                }
            }
            void Camera()
            {
                var p = leads[view];
                if (!p.Spawned) return;
                CameraJumper.TryHideWorld();
                if (Find.CurrentMap != p.Map) Current.Game.CurrentMap = p.Map;
                Find.CameraDriver.SetRootPosAndSize((view == 0 ? home : p.Position).ToVector3Shifted(), 42f);
            }
            Camera();
            yield return Until(() =>
            {
                meter.Frame(normalStart >= 0 ? "normal" : returning ? "return" : "outbound", views[view]);
                var dlg = Find.WindowStack.WindowOfType<Dialog_Trade>();
                // Inspect the arrival before Camera() hides the world and switches maps.
                if (!purchased && dlg != null)
                    SelfTest.Check(!meter.QueuedPlanet && !WorldRendererUtility.WorldSelected &&
                        buyers.Contains(TradeSession.playerNegotiator) && Find.CurrentMap == TradeSession.playerNegotiator.Map,
                        "expedition trade opened on the negotiator's local map without generating the planet view");
                Find.TickManager.CurTimeSpeed = normalStart >= 0 ? TimeSpeed.Normal : TimeSpeed.Ultrafast;
                int now = Find.TickManager.TicksGame;
                if (now - lastWork >= 15)
                {
                    KeepAlive(crew);
                    Work();
                    lastWork = now;
                }
                if (normalStart >= 0)
                {
                    if (now - normalStart >= 180)
                    {
                        if (view == views.Length - 1)
                        {
                            normalStart = -1;
                            normalProbe = false;
                            switchAt = meter.Seconds + 7.5;
                            Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
                        }
                        else { view++; normalStart = now; }
                    }
                    if (normalStart >= 0) { Camera(); return false; }
                }
                if (meter.Seconds >= switchAt)
                {
                    view = (view + 1) % 4;
                    switchAt += 7.5;
                    SelfTest.Info($"expedition view={views[view]} tick={now} windows={Windows.All.Count} mining={miners.Count(p => p.CurJobDef == JobDefOf.Mine)} mined={mined} trade={Distances(buyers, marketGoal)}:{trade.WaitReason} scout={Distances(scouts, scoutGoal)}:{scout.WaitReason} foot={Distances(walkers, footGoal)}");
                }
                Camera();
                if (crew.Any(p => !p.Spawned)) return false;
                if (!purchased && dlg != null)
                {
                    var deal = TradeSession.deal;
                    var item = deal.AllTradeables.First(t => !t.IsCurrency && t.ThingDef.category == ThingCategory.Item &&
                        t.CountHeldBy(Transactor.Trader) > 0 && t.GetPriceFor(TradeAction.PlayerBuys) is > 1 and < 400);
                    int stock = Count(item.ThingDef), money = Count(ThingDefOf.Silver);
                    item.AdjustTo(1);
                    deal.UpdateCurrencyCount();
                    purchased = TradeSession.trader == market && deal.TryExecute(out bool changed) && changed &&
                        money == 1000 && Count(ThingDefOf.Silver) < money && Count(item.ThingDef) == stock + 1;
                    dlg.Close(false);
                    if (!SelfTest.Check(purchased, $"expedition purchase item={item.ThingDef.defName} silver={Count(ThingDefOf.Silver)}")) return true;
                }
                if (Loading.Busy) return false;
                peak = Math.Max(peak, Windows.All.Count);
                if (now - lastWalk >= 120)
                {
                    Resume(scout);
                    Resume(trade);
                    // Arrival stops the march when the leader arrives. Let the other
                    // member catch up, then hold the pair while the other groups walk.
                    Gather(walkers, returning ? origin : footGoal);
                    if (!scout.HasOrder) Gather(scouts, returning ? origin : scoutGoal);
                    if (purchased && !trade.HasOrder) Gather(buyers, returning ? origin : marketGoal);
                    lastWalk = now;
                }
                if (!returning && purchased && !scout.HasOrder && walkers.All(p => Near(p, footGoal)) &&
                    scouts.All(p => Near(p, scoutGoal)) && buyers.All(p => Near(p, marketGoal)))
                {
                    if (!SelfTest.Check(leads.Select(p => p.Map).Distinct().Count() == 4 && !trade.Destroyed && !scout.Destroyed,
                        "expedition: all three groups at their destinations in separate windows")) return true;
                    if (normalProbe)
                    {
                        view = 0;
                        normalStart = now;
                        Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
                        Camera();
                        return false;
                    }
                    returning = true;
                    foreach (var p in scouts.Concat(buyers)) p.drafter.Drafted = false;
                    trade.OrderToCell(tile, origin, CaravanArrivalKind.Travel, null);
                    scout.OrderToCell(tile, origin, CaravanArrivalKind.Travel, null);
                    walkers[0].Map.GetComponent<Window>().WalkToGlobal(walkers, origin);
                }
                return returning && Windows.All.Count == 1 && !OpenWorldCaravan.All.Any() && crew.Take(6).All(p => Near(p, origin));
            });
            meter.Report();
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            if (!returning) yield break;
            SelfTest.Check(returning && purchased && peak >= 4 && mined >= 20 && crew.All(p => p.Spawned && p.Map == miners[0].Map && !p.Dead),
                $"expedition merged workers={miners.Count} mined={mined} peak={peak} resumes={resumes}");
            TravelInvariant("merged", "expedition");
            CheckLocationCounts();
            if (GenCommandLine.CommandLineArgPassed("openWorldNormalProbe"))
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                CameraJumper.TryShowWorld();
                yield return Frames(5);
                SelfTest.Check(WorldRendererUtility.WorldSelected && !LongEventHandler.ShouldWaitForEvent,
                    $"expedition first manual planet view after trade opened in {timer.Elapsed.TotalMilliseconds:F1} ms");
                CameraJumper.TryHideWorld();
                yield return Frames(2);
            }
        }
    }
}
