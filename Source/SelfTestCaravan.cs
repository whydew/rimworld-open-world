using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        public static IEnumerable<Func<bool>> Caravan()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            CatchUp.Enabled = false;
            Windows.AutoSplit = true;
            Windows.AutoMerge = true;

            var homeWindow = Find.CurrentMap.GetComponent<Window>();
            var group = homeWindow.Group.Where(p => p.IsColonistPlayerControlled).ToList();
            if (!SelfTest.Check(group.Count >= 2, "caravan: at least two colonists")) yield break;

            SelfTest.Check(!FastTravel.Enabled, "caravan: fast travel is opt-in (off by default)");
            var markerOpts = WorldMapUi.MarkerOptions(group);
            SelfTest.Check(!markerOpts.Any(o => o.Label.StartsWith("Fast travel")) && markerOpts.Any(o => o.Label.StartsWith("Form caravan")),
                "caravan: colonist marker hides fast travel by default and offers Form caravan");

            var homeChunk = Windows.Chunk(homeWindow, group[0]);
            // The scout negotiates trades later, so it must be capable of social work.
            var scout = group.FirstOrDefault(p => p.skills?.GetSkill(SkillDefOf.Social)?.TotallyDisabled == false) ?? group[1];
            var stayColonist = group.First(p => p != scout);
            foreach (var p in group) WindowTeleport(p, homeChunk);
            foreach (var p in group) p.drafter.Drafted = false; // teleport fixture drafts; a drafted member pauses the caravan

            // Give the caravan a pack animal and cargo.
            var muffalo = PawnGenerator.GeneratePawn(DefDatabase<PawnKindDef>.GetNamed("Muffalo"));
            muffalo.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(muffalo, scout.Position + IntVec3.East, homeWindow.map);
            int muffaloId = muffalo.thingIDNumber;

            var silver = ThingMaker.MakeThing(ThingDefOf.Silver);
            silver.stackCount = 400;
            muffalo.inventory.innerContainer.TryAdd(silver);
            var meal = ThingMaker.MakeThing(ThingDefOf.MealSurvivalPack);
            meal.stackCount = 10;
            muffalo.inventory.innerContainer.TryAdd(meal);

            // Ensure Dialog_FormCaravan builds a local departure spot instead of the 750x750 wrap edge.
            var formDialog = new Dialog_FormCaravan(homeWindow.map);
            Find.WindowStack.Add(formDialog);
            yield return Frames(2);
            Find.WorldRoutePlanner.Stop();
            CameraJumper.TryHideWorld();
            var tr = Traverse.Create(formDialog);
            var transferables = tr.Field<List<TransferableOneWay>>("transferables").Value;
            foreach (var t in transferables)
                if (t.AnyThing == scout || t.AnyThing == muffalo) t.AdjustTo(1);
            var eastDestTile = new PlanetTile(GlobalGrid.Current.TileAtChunk(homeChunk.x + 12, homeChunk.z), Find.WorldGrid.Surface);
            formDialog.Notify_ChoseRoute(eastDestTile);
            bool startedForming = tr.Method("TryFormAndSendCaravan").GetValue<bool>();
            formDialog.Close(false);
            SelfTest.Check(startedForming && scout.IsFormingCaravan(), "caravan: Dialog_FormCaravan starts on-map formation without wrap-edge exit");
            var formingLord = scout.GetLord();
            var formingJob = formingLord?.LordJob as LordJob_FormAndSendCaravan;
            SelfTest.Check(formingJob != null && formingJob.ExitSpot.DistanceTo(scout.Position) < 60,
                $"caravan: departure spot stays local to group (dist={formingJob?.ExitSpot.DistanceTo(scout.Position):F1})");

            // Complete departure via CaravanExitMapUtility (same path as LordToil_PrepareCaravan_Leave / DEV send).
            var targetChunk = homeChunk + new IntVec3(Windows.LinkDistance + 3, 0, 0);
            var destTile = new PlanetTile(GlobalGrid.Current.TileAtChunk(targetChunk.x, targetChunk.z), Find.WorldGrid.Surface);
            if (Find.World.Impassable(destTile))
            {
                targetChunk = homeChunk + new IntVec3(-(Windows.LinkDistance + 3), 0, 0);
                destTile = new PlanetTile(GlobalGrid.Current.TileAtChunk(targetChunk.x, targetChunk.z), Find.WorldGrid.Surface);
            }
            // Clear a flat lane to guarantee reliable walking in any seed.
            int minCx = Math.Min(homeChunk.x, targetChunk.x), maxCx = Math.Max(homeChunk.x, targetChunk.x);
            for (int cx = minCx; cx <= maxCx; cx++)
            {
                if (!homeWindow.Owns(cx, homeChunk.z)) continue;
                var slot = homeWindow.SlotRect(cx, homeChunk.z);
                int zMid = slot.CenterCell.z;
                for (int x = slot.minX; x <= slot.maxX; x++)
                    for (int z = zMid - 2; z <= zMid + 2; z++)
                    {
                        var c = new IntVec3(x, 0, z);
                        foreach (var th in c.GetThingList(homeWindow.map).Where(t => !(t is Pawn)).ToList()) th.Destroy(DestroyMode.Vanish);
                        homeWindow.map.terrainGrid.SetTerrain(c, TerrainDefOf.Soil);
                        homeWindow.map.roofGrid.SetRoof(c, null);
                    }
            }
            homeWindow.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();

            CaravanExitMapUtility.ExitMapAndCreateCaravan(new[] { scout, muffalo }, Faction.OfPlayer, homeWindow.map.Tile, homeWindow.map.Tile, destTile, sendMessage: false);
            var owc = OpenWorldCaravan.ForPawn(scout);
            if (!SelfTest.Check(owc != null && scout.Spawned && muffalo.Spawned && Find.WorldObjects.AllWorldObjects.Contains(owc),
                "caravan: created OpenWorldCaravan keeps pawns spawned and adds visible world object")) yield break;
            owc.IgnoreNightRest = true;
            var targetGlobal = OpenWorldCaravan.CellOfTile(destTile);
            owc.OrderToCell(destTile, targetGlobal, CaravanArrivalKind.Travel, null);
            float? foodWithPack = owc.CarriedFoodDays();
            int packedMeals = meal.stackCount;
            meal.stackCount = 1;
            float? foodWithOneMeal = owc.CarriedFoodDays();
            meal.stackCount = packedMeals;
            SelfTest.Check(foodWithPack > foodWithOneMeal && foodWithOneMeal > 0f,
                $"caravan: the food estimate counts edible supplies in the pack animal's inventory ({foodWithPack:F2} vs {foodWithOneMeal:F2} days)");

            SelfTest.Check(Find.Storyteller.AllIncidentTargets.Contains(owc), "caravan: OpenWorldCaravan is an active Storyteller incident target");
            var ui = WorldMapUi.Current; ui.Refresh(true);
            SelfTest.Check(!ui.Colonists.Any(c => c.Pawn == scout) && ui.Colonists.Any(c => c.Pawn == stayColonist),
                "caravan: world map replaces caravan colonist dot with caravan icon while keeping home dot");

            // March out past LinkDistance so AutoSplit creates a caravan window containing both scout and muffalo.
            Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
            var timer = Stopwatch.StartNew();
            yield return () =>
            {
                if (Loading.Busy) return false;
                if (Windows.All.Count >= 2 && scout.Map != homeWindow.map) return true;
                if (timer.Elapsed.TotalSeconds > 60) return true;
                KeepAlive(Windows.All.SelectMany(w => w.Group).ToList());
                Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
                return false;
            };
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            yield return () => !Loading.Busy;
            if (!SelfTest.Check(Windows.All.Count == 2 && scout.Map != homeWindow.map && muffalo.Map == scout.Map,
                $"caravan: AutoSplit moves both colonist and pack animal into caravan window (maps={Windows.All.Count}, sameMap={muffalo.Map == scout.Map}, " +
                $"wait={owc.WaitReason}, paused={owc.Paused}, order={owc.HasOrder}, scout={scout.Map?.GetComponent<Window>()?.GlobalCell(scout.Position)} job={scout.CurJobDef}, " +
                $"muffalo={muffalo.Position} job={muffalo.CurJobDef}, target={owc.TargetCell}, route={owc.RouteIndex}/{owc.RouteTiles.Count})")) yield break;
            SelfTest.Check(muffalo.inventory.innerContainer.Any(t => t.def == ThingDefOf.Silver && t.stackCount == 400),
                "caravan: pack animal retains cargo across window split");
            int estimate = owc.EstimateTicks(owc.RemainingCells), estimateTick = Find.TickManager.TicksGame;
            string inspect = owc.GetInspectString();
            SelfTest.Check(owc.HasOrder && estimate > 0 && inspect.Contains("Arrives in about") && inspect.Contains("Carried food for people:"),
                $"caravan: inspect pane compares carried food with the arrival estimate ({owc.RemainingCells:F0} cells, {estimate} ticks)");

            // Wait until caravan arrives at its destination tile.
            Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
            timer.Restart();
            yield return () =>
            {
                if (!owc.HasOrder || timer.Elapsed.TotalSeconds > 60) return true;
                KeepAlive(Windows.All.SelectMany(w => w.Group).ToList());
                Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
                return false;
            };
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(!owc.HasOrder && owc.LiveWindow == scout.Map.GetComponent<Window>(),
                "caravan: auto-move arrives at destination and clears order");
            SelfTest.Check(Find.Archive.ArchivablesListForReading.OfType<Message>()
                .Count(m => m.text.StartsWith($"{owc.LabelCap} arrived at ")) == 1,
                "caravan: ordinary travel posts one arrival notification");
            int actual = Find.TickManager.TicksGame - estimateTick;
            SelfTest.Check(estimate >= actual / 3 && estimate <= actual * 3, $"caravan: arrival estimate {estimate} ticks within 3x of actual {actual} ticks");
            string homeEta = owc.EstimateTo(homeWindow.map.Tile);
            SelfTest.Check(homeEta != null && homeEta.StartsWith("about "), $"caravan: destination picker estimates the trip home ({homeEta})");

            // Test drafting pauses active movement.
            owc.OrderToCell(destTile, targetGlobal + new IntVec3(100, 0, 0), CaravanArrivalKind.Travel, null);
            scout.drafter.Drafted = true;
            yield return WindowTicks(20); Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            yield return WindowTicks(20); Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(owc.Paused && owc.WaitReason == "Member drafted" && owc.RecoveryHint().Contains("Undraft") && owc.GetInspectString().Contains("Travel after resuming"),
                "caravan: drafting stops travel and the reason persists across ticks");
            scout.drafter.Drafted = false;
            owc.Paused = false;

            var manualJob = JobMaker.MakeJob(JobDefOf.Goto, scout.Position);
            SelfTest.Check(scout.jobs.TryTakeOrderedJob(manualJob) && owc.Paused && owc.WaitReason == "Member given a manual order",
                "caravan: a manual order pauses travel and explains the stop");
            owc.Paused = false;

            // Test random caravan events directly on the live Window map.
            foreach (var defName in new[] { "Ambush", "ManhunterAmbush" })
            {
                var inc = IncidentDef.Named(defName);
                var parms = StorytellerUtility.DefaultParmsNow(inc.category, owc);
                parms.points = Math.Max(parms.points, 400f);
                parms.forced = true; // skip storyteller gates (early-game big-threat grace); our CanFireNowSub patch still runs
                SelfTest.Check(owc.CanFireCaravanIncident, $"caravan: caravan accepts {defName} while marching away from home " +
                    $"(order={owc.HasOrder}, paused={owc.Paused}, event={owc.EventPaused}, away={owc.AwayFromHome()}, threat={owc.HasActiveThreat()}, " +
                    $"building={owc.LiveWindow?.Building}, transferring={owc.LiveWindow?.Transferring})");
                SelfTest.Check(inc.Worker.CanFireNow(parms) && inc.Worker.TryExecute(parms),
                    $"caravan: {defName} fires on OpenWorldCaravan");
                var hostiles = owc.LiveWindow.map.attackTargetsCache.TargetsHostileToFaction(Faction.OfPlayer)
                    .Select(t => t.Thing as Pawn).Where(p => p != null && p.Spawned).ToList();
                SelfTest.Check(hostiles.Count > 0 && owc.Paused && owc.WaitReason == "Ambush",
                    $"caravan: {defName} spawns {hostiles.Count} hostiles on live window and pauses caravan");
                foreach (var h in hostiles) h.Destroy(DestroyMode.Vanish);
                owc.Paused = false;
            }

            // Test CaravanDemand & CaravanMeeting dialogs.
            foreach (var defName in new[] { "CaravanDemand", "CaravanMeeting" })
            {
                var inc = IncidentDef.Named(defName);
                var parms = StorytellerUtility.DefaultParmsNow(inc.category, owc);
                parms.points = Math.Max(parms.points, 300f);
                parms.forced = true;
                SelfTest.Check(inc.Worker.CanFireNow(parms) && inc.Worker.TryExecute(parms) && owc.EventPaused && owc.WaitReason == "Encounter in progress",
                    $"caravan: {defName} opens encounter dialog and event-pauses caravan");
                var dlg = Find.WindowStack.Windows.OfType<Dialog_NodeTreeWithFactionInfo>().LastOrDefault();
                if (dlg != null)
                {
                    var node = Traverse.Create(dlg).Field<DiaNode>("curNode").Value;
                    // Demand -> fight (last; giving may hand over a random member), Meeting -> move on (last).
                    node?.options?.LastOrDefault()?.action?.Invoke();
                    dlg.Close(false);
                }
                var attackers = owc.LiveWindow.map.attackTargetsCache.TargetsHostileToFaction(Faction.OfPlayer)
                    .Select(t => t.Thing as Pawn).Where(p => p != null && p.Spawned).ToList();
                SelfTest.Check(!owc.EventPaused && (defName == "CaravanDemand" ? owc.Paused && attackers.Count > 0 : !owc.Paused && attackers.Count == 0),
                    $"caravan: resolving {defName} ends the encounter (paused={owc.Paused}, attackers={attackers.Count})");
                foreach (var h in attackers) h.Destroy(DestroyMode.Vanish);
                owc.EventPaused = owc.Paused = false;
            }

            // Test save/load round-trip with active OpenWorldCaravan.
            owc.OrderToCell(destTile, targetGlobal + new IntVec3(50, 0, 0), CaravanArrivalKind.Travel, null);
            owc.GetGizmos().OfType<Command_Toggle>().Single(c => c.defaultLabel == "CommandPauseCaravan".Translate()).toggleAction();
            int owcId = owc.ID;
            var game = Current.Game;
            GameDataSaveLoader.SaveGame("OpenWorld_caravan_selftest");
            GameDataSaveLoader.LoadGame("OpenWorld_caravan_selftest");
            yield return () => Current.Game != game && Current.ProgramState == ProgramState.Playing && Find.CurrentMap?.GetComponent<Window>().Initialized == true;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            owc = OpenWorldCaravan.All.SingleOrDefault(c => c.ID == owcId);
            scout = owc?.Members.FirstOrDefault(p => p.IsColonist);
            muffalo = owc?.Members.FirstOrDefault(p => p.thingIDNumber == muffaloId);
            SelfTest.Check(owc != null && owc.HasOrder && owc.Paused && owc.WaitReason == "Paused by player" &&
                scout != null && scout.Spawned && muffalo != null && muffalo.Spawned,
                "caravan: order, player pause reason, colonist and pack animal survive save/load");

            if (owc != null)
            {
                var order = owc.TargetCell;
                var pause = owc.GetGizmos().OfType<Command_Toggle>().Single(c => c.defaultLabel == "CommandPauseCaravan".Translate());
                pause.toggleAction();
                SelfTest.Check(!owc.Paused && !owc.EventPaused && owc.TargetCell == order && owc.WaitReason != "Paused by player",
                    "caravan: resume after reload clears the interruption and preserves the waypoint");
                pause.toggleAction();
            }

            // Test trading with a peaceful settlement via Settlement_TraderTracker & Dialog_Trade.
            var peaceful = Find.WorldObjects.Settlements.FirstOrDefault(s => s.Faction != null && s.Faction != Faction.OfPlayer && !s.Faction.HostileTo(Faction.OfPlayer) && s.CanTradeNow);
            if (peaceful != null && scout != null)
            {
                var negotiator = owc.FindNegotiator(peaceful) ?? scout;
                var tradeDlg = new Dialog_Trade(negotiator, peaceful);
                Find.WindowStack.Add(tradeDlg);
                yield return Frames(2);
                SelfTest.Check(Find.WindowStack.Windows.Contains(tradeDlg) && TradeSession.Active &&
                    TradeSession.deal.AllTradeables.Any(t => t.ThingDef == ThingDefOf.Silver && t.CountHeldBy(Transactor.Colony) > 0),
                    "caravan: settlement deal includes spendable caravan silver");
                tradeDlg.Close(false);
                TradeSession.Close();
            }

            // Order caravan back home and verify AutoMerge + disband.
            if (owc != null)
            {
                // The load replaced every Window and pawn; find the home group again.
                homeWindow = Windows.All.First(w => w.Group.Any(p => p.IsColonist && !owc.Members.Contains(p)));
                stayColonist = homeWindow.Group.First(p => p.IsColonist && !owc.Members.Contains(p));
                var homeUi = WorldMapUi.Current;
                homeUi.Refresh(true);
                var home = homeUi.Base?.Target() ?? Destinations.Current.Entries.FirstOrDefault(d => d.Landing);
                owc.IgnoreNightRest = true;
                var notification = $"{owc.LabelCap} returned home.";
                var returnHome = owc.GetGizmos().OfType<Command_Action>().Single(c => c.defaultLabel == "Return home");
                returnHome.action();
                SelfTest.Check(home != null && owc.HasOrder && !owc.Paused && owc.ArrivalKind == CaravanArrivalKind.ReturnHome &&
                    Windows.Distance(home.Arrival, new IntVec3(GlobalGrid.FloorDiv(owc.TargetCell.x, 50), 0, GlobalGrid.FloorDiv(owc.TargetCell.z, 50))) == 0,
                    "caravan: Return home replaces a paused order and heads to the player base or landing site");
                Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
                timer.Restart();
                yield return () =>
                {
                    if (Loading.Busy) return false;
                    if (Windows.All.Count == 1 && !OpenWorldCaravan.All.Any()) return true;
                    if (timer.Elapsed.TotalSeconds > 90) return true;
                    KeepAlive(Windows.All.SelectMany(w => w.Group).ToList());
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
                    return false;
                };
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                yield return () => !Loading.Busy;
                SelfTest.Check(Windows.All.Count == 1 && !OpenWorldCaravan.All.Any() && muffalo.Spawned && muffalo.Map == stayColonist.Map,
                    "caravan: returning home merges caravan window and pack animal back into home base and disbands");
                SelfTest.Check(Find.Archive.ArchivablesListForReading.OfType<Message>().Count(m => m.text == notification) == 1,
                    "caravan: returning home posts one arrival notification");
            }

            TravelInvariant("caravan", "caravan");
            SelfTest.Check(SelfTest.Errors == 0, $"caravan: zero red errors ({SelfTest.Errors})");
            CatchUp.Enabled = true;
        }
    }
}
