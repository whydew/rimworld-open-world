using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using Verse.Sound;

namespace OpenWorld
{
    // Caravans stay spawned on live Open World windows instead of despawning into world-only dots.
    // Wrap-edge map exits remain blocked so pawns cannot vanish off a window's ring boundary.
    public static class Caravans
    {
        public static bool Off => Current.Game != null && Find.Maps.Any(Windows.IsWindow);

        public static bool IsFormCommand(Gizmo gizmo) => gizmo is Command command &&
            (command.tutorTag == "FormCaravan" || command.tutorTag == "ReformCaravan" ||
             command.icon == Settlement.FormCaravanCommand);

        // Include active player Windows in WorldGizmoUtility.RefreshSettlements so "Form caravan"
        // and "Send caravan" still work after relocating away from the initial Settlement map.
        [HarmonyPatch(typeof(WorldGizmoUtility), "RefreshSettlements")]
        static class WorldFormOrigins
        {
            static void Postfix(List<MapParent> ___settlements)
            {
                if (!Off) return;
                foreach (var w in Windows.All)
                {
                    if (w.Building || w.Idle) continue;
                    if (!w.Group.Any(p => p.IsColonistPlayerControlled)) continue;
                    if (w.map.Parent != null && !___settlements.Contains(w.map.Parent))
                        ___settlements.Add(w.map.Parent);
                }
            }
        }

        // On an Open World Window, the map's outer edge is a distant wrap seam (and possibly void/fogged).
        // Pick a local packing spot and a nearby unfogged departure cell instead.
        [HarmonyPatch(typeof(Dialog_FormCaravan), "TryFormAndSendCaravan")]
        static class FormOnWindow
        {
            static readonly MethodInfo checkForErrors = AccessTools.Method(typeof(Dialog_FormCaravan), "CheckForErrors");

            static bool Prefix(
                Dialog_FormCaravan __instance,
                Map ___map,
                List<TransferableOneWay> ___transferables,
                PlanetTile ___startingTile,
                PlanetTile ___destinationTile,
                IntVec3 ___designatedMeetingPoint,
                ref bool __result)
            {
                if (!Windows.IsWindow(___map)) return true;

                var w = ___map.GetComponent<Window>();
                var pawns = TransferableUtility.GetPawnsFromTransferables(___transferables);
                var starting = ___startingTile;
                if (!starting.Valid)
                {
                    starting = CaravanExitMapUtility.RandomBestExitTileFrom(___map);
                    if (!starting.Valid) starting = ___map.Tile;
                    Traverse.Create(__instance).Field("startingTile").SetValue(starting);
                }

                if (!(bool)checkForErrors.Invoke(__instance, new object[] { pawns }))
                {
                    __result = false;
                    return false;
                }

                var root = pawns.Aggregate(IntVec3.Zero, (acc, p) => acc + p.Position) / pawns.Count;
                IntVec3 meetingPoint = ___designatedMeetingPoint;
                if (!meetingPoint.IsValid)
                {
                    var packingSpot = ___map.listerThings.ThingsOfDef(ThingDefOf.CaravanPackingSpot)
                        .FirstOrDefault(t => t.Spawned && pawns.Any(p => p.IsColonist && !p.Downed && p.CanReach(t.Position, PathEndMode.OnCell, Danger.Deadly)));
                    if (packingSpot != null) meetingPoint = packingSpot.Position;
                    else if (!RCellFinder.TryFindRandomSpotJustOutsideColony(root, ___map, out meetingPoint))
                        meetingPoint = CellFinder.StandableCellNear(root, ___map, 6f);
                }

                IntVec3 exitSpot = FindDepartureCell(w, pawns, meetingPoint, ___destinationTile);
                if (!exitSpot.IsValid) exitSpot = meetingPoint;

                var badRoamer = pawns.Find(ropee => AnimalPenUtility.NeedsToBeManagedByRope(ropee) &&
                    !pawns.Any(roper => roper.IsColonist &&
                        GatherAnimalsAndSlavesForCaravanUtility.CanRoperTakeAnimalToDest(roper, ropee, exitSpot) &&
                        GatherAnimalsAndSlavesForCaravanUtility.CanRoperTakeAnimalToDest(roper, ropee, meetingPoint)));
                if (badRoamer != null)
                {
                    Messages.Message("CaravanRoamerCannotReachSpots".Translate(badRoamer.LabelShort, badRoamer), badRoamer, MessageTypeDefOf.CautionInput, false);
                    __result = false;
                    return false;
                }

                CaravanFormingUtility.StartFormingCaravan(
                    pawns.Where(x => !x.Downed).ToList(),
                    pawns.Where(x => x.Downed).ToList(),
                    Faction.OfPlayer,
                    ___transferables,
                    meetingPoint,
                    exitSpot,
                    starting,
                    ___destinationTile);

                Messages.Message("CaravanFormationProcessStarted".Translate(), pawns[0], MessageTypeDefOf.PositiveEvent, false);
                if (ModsConfig.BiotechActive && pawns.Any(p => p.RaceProps.IsMechanoid))
                    LessonAutoActivator.TeachOpportunity(ConceptDefOf.MechsInCaravans, OpportunityType.GoodToKnow);

                __result = true;
                return false;
            }
        }

        static IntVec3 FindDepartureCell(Window w, List<Pawn> pawns, IntVec3 meetingPoint, PlanetTile destinationTile)
        {
            var map = w.map;
            var lead = pawns.FirstOrDefault(p => p.IsColonist && !p.Downed) ?? pawns[0];
            var globalStart = w.GlobalCell(meetingPoint);
            float dirX = 1f, dirZ = 0f;
            if (destinationTile.Valid)
            {
                var goal = OpenWorldCaravan.CellOfTile(destinationTile);
                int circ = GlobalGrid.Current.CircumferenceCells;
                int dx = GlobalGrid.Mod(goal.x - globalStart.x + circ / 2, circ) - circ / 2;
                int dz = goal.z - globalStart.z;
                float len = Mathf.Sqrt(dx * dx + dz * dz);
                if (len > 1f) { dirX = dx / len; dirZ = dz / len; }
            }

            foreach (int dist in new[] { 12, 8, 5, 2 })
            {
                var candidateGlobal = globalStart + new IntVec3(Mathf.RoundToInt(dirX * dist), 0, Mathf.RoundToInt(dirZ * dist));
                int cx = GlobalGrid.FloorDiv(candidateGlobal.x, 50), cz = GlobalGrid.FloorDiv(candidateGlobal.z, 50);
                int wx = w.OriginX + GlobalGrid.Mod(cx - w.OriginX, GlobalGrid.Current.CircumferenceChunks);
                if (!w.Owns(wx, cz) || w.Pending.Contains(w.SlotIndex(wx, cz))) continue;
                var local = w.LocalCell(new IntVec3(wx * 50 + GlobalGrid.Mod(candidateGlobal.x, 50), 0, candidateGlobal.z));
                if (!local.InBounds(map)) continue;
                var near = CellFinder.StandableCellNear(local, map, 4f, c =>
                    !c.Fogged(map) && c.x != w.EastEdge && c.z != w.NorthEdge &&
                    pawns.Where(p => p.IsColonist && !p.Downed).All(p => p.CanReach(c, PathEndMode.Touch, Danger.Deadly)));
                if (near.IsValid && lead.CanReach(near, PathEndMode.Touch, Danger.Deadly)) return near;
            }
            return meetingPoint;
        }

        [HarmonyPatch(typeof(Dialog_FormCaravan), "TryReformCaravan")]
        static class ReformOnWindow
        {
            static readonly MethodInfo checkForErrors = AccessTools.Method(typeof(Dialog_FormCaravan), "CheckForErrors");
            static readonly MethodInfo addItems = AccessTools.Method(typeof(Dialog_FormCaravan), "AddItemsFromTransferablesToRandomInventories");

            static bool Prefix(Dialog_FormCaravan __instance, Map ___map, List<TransferableOneWay> ___transferables, PlanetTile ___destinationTile, ref bool __result)
            {
                if (!Windows.IsWindow(___map)) return true;
                var pawns = TransferableUtility.GetPawnsFromTransferables(___transferables);
                if (!(bool)checkForErrors.Invoke(__instance, new object[] { pawns }))
                {
                    __result = false;
                    return false;
                }
                addItems.Invoke(__instance, new object[] { pawns });
                var caravan = CaravanExitMapUtility.ExitMapAndCreateCaravan(pawns, Faction.OfPlayer, ___map.Tile, ___map.Tile, ___destinationTile, sendMessage: false);
                var owc = OpenWorldCaravan.ForPawn(pawns[0]);
                TaggedString msg = "MessageReformedCaravan".Translate();
                Messages.Message(msg, owc ?? (LookTargets)pawns[0], MessageTypeDefOf.TaskCompletion, false);
                __result = true;
                return false;
            }
        }

        // Keep pawns spawned on their Open World Window and launch an OpenWorldCaravan instead of despawning.
        [HarmonyPatch(typeof(CaravanExitMapUtility), nameof(CaravanExitMapUtility.ExitMapAndCreateCaravan),
            typeof(IEnumerable<Pawn>), typeof(Faction), typeof(PlanetTile), typeof(PlanetTile), typeof(PlanetTile), typeof(bool))]
        static class CreateOnExit
        {
            static readonly AccessTools.FieldRef<LordJob_FormAndSendCaravan, bool> sentRef =
                AccessTools.FieldRefAccess<LordJob_FormAndSendCaravan, bool>("caravanSent");

            static bool Prefix(IEnumerable<Pawn> pawns, Faction faction, PlanetTile exitFromTile, PlanetTile directionTile, PlanetTile destinationTile, bool sendMessage, ref Caravan __result)
            {
                var list = pawns?.Where(p => p != null && !p.Dead && !p.Destroyed).ToList();
                if (list == null || !list.Any(p => p.Spawned && Windows.IsWindow(p.Map))) return true;

                // End any forming-caravan lords cleanly without unloading packed inventory.
                var lords = new HashSet<Lord>();
                foreach (var p in list)
                {
                    if (p.GetLord() is Lord lord && lord.LordJob is LordJob_FormAndSendCaravan job)
                    {
                        sentRef(job) = true;
                        lords.Add(lord);
                    }
                    p.roping?.BreakAllRopes();
                    p.jobs?.EndCurrentJob(JobCondition.InterruptForced);
                }
                foreach (var lord in lords)
                    lord.lordManager.RemoveLord(lord);

                // Also merge into an existing OpenWorldCaravan if reforming? Create fresh caravan for the departed group.
                foreach (var p in list)
                    if (OpenWorldCaravan.ForPawn(p) is OpenWorldCaravan old && !old.Destroyed)
                    {
                        old.Members.Remove(p);
                        if (!old.Members.Any(m => CaravanUtility.IsOwner(m, Faction.OfPlayer))) old.Destroy();
                    }

                var owc = OpenWorldCaravan.Create(list, faction, destinationTile);
                if (sendMessage && owc != null)
                {
                    TaggedString msg = "MessageFormedCaravan".Translate(owc.Label).CapitalizeFirst();
                    if (owc.HasOrder && owc.TargetSettlement != null)
                        msg += " " + "MessageFormedCaravan_Orders".Translate() + ": " + owc.TargetSettlement.Label + ".";
                    Messages.Message(msg, owc, MessageTypeDefOf.TaskCompletion);
                }

                __result = null;
                return false;
            }
        }

        // Still block raw wrap-edge map exits so pawns never despawn off the ring boundary.
        [HarmonyPatch(typeof(CaravanExitMapUtility), nameof(CaravanExitMapUtility.ExitMapAndJoinOrCreateCaravan))]
        static class JoinOnExit
        {
            static bool Prefix(Pawn pawn) => !Windows.IsWindow(pawn.Map);
        }

        [HarmonyPatch(typeof(ExitMapGrid), "get_MapUsesExitGrid")]
        static class ExitGrid
        {
            static bool Prefix(Map ___map, ref bool __result)
            {
                if (!Windows.IsWindow(___map)) return true;
                __result = false;
                return false;
            }
        }

        // A roaming player animal reaching its exit cell would immediately
        // request the same job again after ExitPawn blocked the departure.
        [HarmonyPatch(typeof(JobGiver_ExitMap), "TryGiveJob")]
        static class PlayerAnimalExit
        {
            static bool Prefix(Pawn pawn, ref Job __result)
            {
                if (pawn.Faction != Faction.OfPlayer || !pawn.RaceProps.Animal || !Windows.IsWindow(pawn.MapHeld)) return true;
                __result = null;
                return false;
            }
        }

        // Player pawns stay on the window. Other pawns leave as in vanilla (to the world), or an exit job
        // that reaches the wrap edge restarts every tick ("started 10 jobs in one tick").
        [HarmonyPatch(typeof(Pawn), nameof(Pawn.ExitMap))]
        static class ExitPawn
        {
            static bool Prefix(Pawn __instance) => !Windows.IsWindow(__instance.Map) || __instance.Faction != Faction.OfPlayer;
        }

        [HarmonyPatch(typeof(FloatMenuOptionProvider_CarryPawnToExit), "GetSingleOptionFor", typeof(Pawn), typeof(FloatMenuContext))]
        static class CarryToExit
        {
            static bool Prefix(FloatMenuContext context, ref FloatMenuOption __result)
            {
                if (!Windows.IsWindow(context.map)) return true;
                __result = null;
                return false;
            }
        }

        // Prevent colony pawns from hauling an active caravan's pack animals back to a pen.
        [HarmonyPatch(typeof(WorkGiver_TakeToPen), nameof(WorkGiver_TakeToPen.JobOnThing))]
        static class SkipPenForCaravanAnimals
        {
            static bool Prefix(Thing t, ref Job __result)
            {
                if (t is Pawn animal && OpenWorldCaravan.IsMember(animal))
                {
                    __result = null;
                    return false;
                }
                return true;
            }
        }

        // Manual right-click orders pause an active OpenWorldCaravan march so the player keeps control.
        [HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.TryTakeOrderedJob))]
        static class PauseCaravanOnManualOrder
        {
            static void Postfix(Pawn ___pawn, bool __result)
            {
                if (!__result || OpenWorldCaravan.IssuingCaravanJob || Window.IssuingWalkJob || ___pawn == null || Mp.Sending) return;
                if (___pawn.IsFormingCaravan()) return;
                var owc = OpenWorldCaravan.ForPawn(___pawn);
                if (owc != null && owc.HasOrder && !owc.Paused && !owc.EventPaused)
                    owc.PauseMarch("Member given a manual order", ___pawn);
            }
        }

        // Right-click world map orders for selected OpenWorldCaravan(s), and block vanilla Caravan travel if Off.
        [HarmonyPatch(typeof(WorldSelector), "HandleWorldClicks")]
        static class WorldTravelClick
        {
            static bool Prefix(WorldSelector __instance)
            {
                if (Event.current.type != EventType.MouseDown || Event.current.button != 1) return true;
                var selected = __instance.SelectedObjects;
                var owCaravans = selected.OfType<OpenWorldCaravan>().Where(c => c.Faction == Faction.OfPlayer).ToList();
                if (owCaravans.Count > 0)
                {
                    if (owCaravans.Count == 1 && selected.Count == 1)
                    {
                        if (!TryOpenSettlementMenu(owCaravans[0]))
                            OrderTile(owCaravans[0], GenWorld.MouseTile());
                    }
                    else
                    {
                        var tile = GenWorld.MouseTile();
                        foreach (var c in owCaravans) OrderTile(c, tile);
                    }
                    Event.current.Use();
                    return false;
                }
                if (Off && __instance.AnyCaravanSelected)
                {
                    Event.current.Use();
                    return false;
                }
                return true;
            }

            static void OrderTile(OpenWorldCaravan owc, PlanetTile tile)
            {
                if (!tile.Valid || tile.Layer != Find.WorldGrid.Surface) return;
                if (Find.World.Impassable(tile) && Find.WorldObjects.SettlementAt(tile) == null)
                {
                    Messages.Message("MessageCantAddWaypointBecauseImpassable".Translate(), MessageTypeDefOf.RejectInput, false);
                    return;
                }
                MpSync.Caravan(owc, MpSync.CaravanOp.ByTile, tile);
                SoundDefOf.ColonistOrdered.PlayOneShotOnCamera();
            }

            static bool TryOpenSettlementMenu(OpenWorldCaravan owc)
            {
                var mousePos = UI.MousePositionOnUI;
                var objects = GenWorldUI.WorldObjectsUnderMouse(mousePos);
                var options = new List<FloatMenuOption>();
                foreach (var obj in objects)
                {
                    if (obj is not Settlement s || s.Faction == Faction.OfPlayer) continue;
                    if (s.Visitable)
                        options.Add(new FloatMenuOption("VisitSettlement".Translate(s.Label), () => MpSync.Caravan(owc, MpSync.CaravanOp.ToSettlement, kind: CaravanArrivalKind.VisitSettlement, settlement: s)));
                    if (s.Faction != null && !s.Faction.def.permanentEnemy && s.CanTradeNow)
                    {
                        var neg = owc.FindNegotiator(s);
                        if (!s.Faction.HostileTo(Faction.OfPlayer))
                        {
                            if (neg != null)
                                options.Add(new FloatMenuOption("TradeWith".Translate(s.Label), () => MpSync.Caravan(owc, MpSync.CaravanOp.ToSettlement, kind: CaravanArrivalKind.Trade, settlement: s)));
                            else
                                options.Add(new FloatMenuOption("TradeWith".Translate(s.Label) + " (" + "CommandTradeFailNoNegotiator".Translate() + ")", null));
                        }
                        else if (neg != null)
                        {
                            options.Add(new FloatMenuOption("OfferGifts".Translate(), () => MpSync.Caravan(owc, MpSync.CaravanOp.ToSettlement, kind: CaravanArrivalKind.OfferGifts, settlement: s)));
                        }
                    }
                    if (s.Attackable)
                    {
                        void AttackOrder() => MpSync.Caravan(owc, MpSync.CaravanOp.ToSettlement, kind: CaravanArrivalKind.AttackSettlement, settlement: s);
                        if (s.Faction != null && s.Faction.AllyOrNeutralTo(Faction.OfPlayer))
                            options.Add(new FloatMenuOption("AttackSettlement".Translate(s.Label), () =>
                                Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation("ConfirmAttackFriendlyFaction".Translate(s.LabelCap, s.Faction.Name), AttackOrder))));
                        else
                            options.Add(new FloatMenuOption("AttackSettlement".Translate(s.Label), AttackOrder));
                    }
                }
                if (options.Count == 0) return false;
                Find.WindowStack.Add(new FloatMenuWorld(options, owc.LabelCap, mousePos));
                return true;
            }
        }

        [HarmonyPatch(typeof(Caravan_PathFollower), nameof(Caravan_PathFollower.StartPath))]
        static class WorldTravel
        {
            static bool Prefix(Caravan ___caravan, ref bool __result)
            {
                if (!Off || !___caravan.IsPlayerControlled) return true;
                __result = false;
                return false;
            }
        }

        // Trading support for OpenWorldCaravan members (settlements and met trader caravans).
        internal static IEnumerable<Thing> ThingsWillingToBuy(OpenWorldCaravan owc)
        {
            foreach (var p in owc.Members)
            {
                if (p == null || p.Dead || p.Destroyed) continue;
                if (p.inventory != null)
                    foreach (var item in p.inventory.innerContainer)
                        yield return item;
                if (!CaravanUtility.IsOwner(p, Faction.OfPlayer))
                    yield return p;
            }
        }

        internal static void GiveSoldThingToTrader(OpenWorldCaravan owc, Thing toGive, int countToGive, Pawn playerNegotiator, ITrader trader, ThingOwner<Thing> stock, List<Pawn> soldPrisoners = null)
        {
            Thing thing = toGive.SplitOff(countToGive);
            thing.PreTraded(TradeAction.PlayerSells, playerNegotiator, trader);
            if (thing is Pawn pawn)
            {
                CaravanInventoryUtility.MoveAllInventoryToSomeoneElse(pawn, owc.Members);
                owc.Members.Remove(pawn);
                if (pawn.Spawned) pawn.DeSpawn();
                if (stock != null)
                {
                    if (!pawn.RaceProps.Humanlike && !stock.TryAdd(pawn, canMergeWithExistingStacks: false))
                        pawn.Destroy();
                }
                else if (trader is Caravan metCaravan)
                {
                    metCaravan.AddPawn(pawn, addCarriedPawnToWorldPawnsIfAny: false);
                    if (pawn.RaceProps.Humanlike) soldPrisoners?.Add(pawn);
                }
            }
            else if (stock != null)
            {
                if (!stock.TryAdd(thing, canMergeWithExistingStacks: false))
                    thing.Destroy();
            }
            else if (trader is Caravan metCaravan)
            {
                var holder = CaravanInventoryUtility.FindPawnToMoveInventoryTo(thing, metCaravan.PawnsListForReading, null);
                if (holder == null || !holder.inventory.innerContainer.TryAdd(thing))
                    thing.Destroy();
            }
        }

        internal static void GiveSoldThingToPlayer(OpenWorldCaravan owc, Thing toGive, int countToGive, Pawn playerNegotiator, ITrader trader, List<Pawn> soldPrisoners = null)
        {
            Thing thing = toGive.SplitOff(countToGive);
            thing.PreTraded(TradeAction.PlayerBuys, playerNegotiator, trader);
            if (thing is Pawn pawn)
            {
                soldPrisoners?.Remove(pawn);
                var w = owc.LiveWindow;
                if (w != null && playerNegotiator.Spawned)
                {
                    if (pawn.IsWorldPawn()) Find.WorldPawns.RemovePawn(pawn);
                    var cell = CellFinder.RandomClosewalkCellNear(playerNegotiator.Position, w.map, 4);
                    GenSpawn.Spawn(pawn, cell, w.map);
                    owc.Members.Add(pawn);
                }
                else
                {
                    Find.WorldPawns.PassToWorld(pawn);
                }
                return;
            }
            var targetPawn = CaravanInventoryUtility.FindPawnToMoveInventoryTo(thing, owc.Members, null);
            if (targetPawn == null || !targetPawn.inventory.innerContainer.TryAdd(thing))
            {
                Log.Error($"[OpenWorld] Could not add bought item {thing} to caravan inventory.");
                thing.Destroy();
            }
        }

        [HarmonyPatch(typeof(Settlement_TraderTracker), nameof(Settlement_TraderTracker.ColonyThingsWillingToBuy))]
        static class SettlementTradeBuyList
        {
            static bool Prefix(Pawn playerNegotiator, ref IEnumerable<Thing> __result)
            {
                if (playerNegotiator.GetCaravan() != null) return true;
                var owc = OpenWorldCaravan.ForPawn(playerNegotiator);
                if (owc == null) return true;
                __result = ThingsWillingToBuy(owc);
                return false;
            }
        }

        [HarmonyPatch(typeof(Settlement_TraderTracker), nameof(Settlement_TraderTracker.GiveSoldThingToTrader))]
        static class SettlementTradeSell
        {
            static readonly MethodInfo regen = AccessTools.Method(typeof(Settlement_TraderTracker), "RegenerateStock");
            static bool Prefix(Settlement_TraderTracker __instance, Thing toGive, int countToGive, Pawn playerNegotiator, ref ThingOwner<Thing> ___stock)
            {
                if (playerNegotiator.GetCaravan() != null) return true;
                var owc = OpenWorldCaravan.ForPawn(playerNegotiator);
                if (owc == null) return true;
                if (___stock == null) regen.Invoke(__instance, null);
                GiveSoldThingToTrader(owc, toGive, countToGive, playerNegotiator, __instance.settlement, ___stock);
                return false;
            }
        }

        [HarmonyPatch(typeof(Settlement_TraderTracker), nameof(Settlement_TraderTracker.GiveSoldThingToPlayer))]
        static class SettlementTradeBuy
        {
            static bool Prefix(Settlement_TraderTracker __instance, Thing toGive, int countToGive, Pawn playerNegotiator)
            {
                if (playerNegotiator.GetCaravan() != null) return true;
                var owc = OpenWorldCaravan.ForPawn(playerNegotiator);
                if (owc == null) return true;
                GiveSoldThingToPlayer(owc, toGive, countToGive, playerNegotiator, __instance.settlement);
                return false;
            }
        }

        [HarmonyPatch(typeof(Caravan_TraderTracker), nameof(Caravan_TraderTracker.ColonyThingsWillingToBuy))]
        static class CaravanTradeBuyList
        {
            static bool Prefix(Pawn playerNegotiator, ref IEnumerable<Thing> __result)
            {
                if (playerNegotiator.GetCaravan() != null) return true;
                var owc = OpenWorldCaravan.ForPawn(playerNegotiator);
                if (owc == null) return true;
                __result = ThingsWillingToBuy(owc);
                return false;
            }
        }

        [HarmonyPatch(typeof(Caravan_TraderTracker), nameof(Caravan_TraderTracker.GiveSoldThingToTrader))]
        static class CaravanTradeSell
        {
            static bool Prefix(Caravan_TraderTracker __instance, Thing toGive, int countToGive, Pawn playerNegotiator, Caravan ___caravan, List<Pawn> ___soldPrisoners)
            {
                if (playerNegotiator.GetCaravan() != null) return true;
                var owc = OpenWorldCaravan.ForPawn(playerNegotiator);
                if (owc == null) return true;
                GiveSoldThingToTrader(owc, toGive, countToGive, playerNegotiator, ___caravan, null, ___soldPrisoners);
                return false;
            }
        }

        [HarmonyPatch(typeof(Caravan_TraderTracker), nameof(Caravan_TraderTracker.GiveSoldThingToPlayer))]
        static class CaravanTradeBuy
        {
            static bool Prefix(Caravan_TraderTracker __instance, Thing toGive, int countToGive, Pawn playerNegotiator, Caravan ___caravan, List<Pawn> ___soldPrisoners)
            {
                if (playerNegotiator.GetCaravan() != null) return true;
                var owc = OpenWorldCaravan.ForPawn(playerNegotiator);
                if (owc == null) return true;
                GiveSoldThingToPlayer(owc, toGive, countToGive, playerNegotiator, ___caravan, ___soldPrisoners);
                return false;
            }
        }

        [HarmonyPatch(typeof(Dialog_Trade), "SetupPlayerCaravanVariables")]
        static class TradeDialogSetup
        {
            static bool Prefix(ref bool ___playerIsCaravan, ref List<Thing> ___playerCaravanAllPawnsAndItems)
            {
                var neg = TradeSession.playerNegotiator;
                if (neg == null || neg.GetCaravan() != null) return true;
                var owc = OpenWorldCaravan.ForPawn(neg);
                if (owc == null) return true;
                ___playerIsCaravan = true;
                ___playerCaravanAllPawnsAndItems = new List<Thing>();
                foreach (var p in owc.Members)
                {
                    if (p == null || p.Dead || p.Destroyed) continue;
                    ___playerCaravanAllPawnsAndItems.Add(p);
                    if (p.inventory != null)
                        ___playerCaravanAllPawnsAndItems.AddRange(p.inventory.innerContainer);
                }
                return false;
            }
        }

        [HarmonyPatch(typeof(Dialog_Trade), "get_MassUsage")]
        static class TradeDialogMassUsage
        {
            static bool Prefix(
                ref bool ___massUsageDirty,
                ref float ___cachedMassUsage,
                List<Thing> ___playerCaravanAllPawnsAndItems,
                List<Tradeable> ___cachedTradeables,
                Tradeable ___cachedCurrencyTradeable,
                ref float __result)
            {
                var neg = TradeSession.playerNegotiator;
                if (neg == null || neg.GetCaravan() != null || OpenWorldCaravan.ForPawn(neg) == null) return true;
                if (___massUsageDirty)
                {
                    ___massUsageDirty = false;
                    TradeSession.deal.UpdateCurrencyCount();
                    if (___cachedCurrencyTradeable != null) ___cachedTradeables.Add(___cachedCurrencyTradeable);
                    ___cachedMassUsage = CollectionsMassCalculator.MassUsageLeftAfterTradeableTransfer(___playerCaravanAllPawnsAndItems, ___cachedTradeables, IgnorePawnsInventoryMode.Ignore);
                    if (___cachedCurrencyTradeable != null) ___cachedTradeables.RemoveLast();
                }
                __result = ___cachedMassUsage;
                return false;
            }
        }

        [HarmonyPatch(typeof(Dialog_Trade), "get_MassCapacity")]
        static class TradeDialogMassCapacity
        {
            static bool Prefix(
                ref bool ___massCapacityDirty,
                ref float ___cachedMassCapacity,
                ref string ___cachedMassCapacityExplanation,
                List<Thing> ___playerCaravanAllPawnsAndItems,
                List<Tradeable> ___cachedTradeables,
                Tradeable ___cachedCurrencyTradeable,
                ref float __result)
            {
                var neg = TradeSession.playerNegotiator;
                if (neg == null || neg.GetCaravan() != null || OpenWorldCaravan.ForPawn(neg) == null) return true;
                if (___massCapacityDirty)
                {
                    ___massCapacityDirty = false;
                    TradeSession.deal.UpdateCurrencyCount();
                    if (___cachedCurrencyTradeable != null) ___cachedTradeables.Add(___cachedCurrencyTradeable);
                    var sb = new StringBuilder();
                    ___cachedMassCapacity = CollectionsMassCalculator.CapacityLeftAfterTradeableTransfer(___playerCaravanAllPawnsAndItems, ___cachedTradeables, sb);
                    ___cachedMassCapacityExplanation = sb.ToString();
                    if (___cachedCurrencyTradeable != null) ___cachedTradeables.RemoveLast();
                }
                __result = ___cachedMassCapacity;
                return false;
            }
        }

        [HarmonyPatch(typeof(Dialog_Trade), "get_TilesPerDay")]
        static class TradeDialogTilesPerDay
        {
            static bool Prefix(
                Dialog_Trade __instance,
                ref bool ___tilesPerDayDirty,
                ref float ___cachedTilesPerDay,
                ref string ___cachedTilesPerDayExplanation,
                List<Thing> ___playerCaravanAllPawnsAndItems,
                List<Tradeable> ___cachedTradeables,
                ref float __result)
            {
                var neg = TradeSession.playerNegotiator;
                if (neg == null || neg.GetCaravan() != null) return true;
                var owc = OpenWorldCaravan.ForPawn(neg);
                if (owc == null) return true;
                if (___tilesPerDayDirty)
                {
                    ___tilesPerDayDirty = false;
                    TradeSession.deal.UpdateCurrencyCount();
                    var sb = new StringBuilder();
                    var tr = Traverse.Create(__instance);
                    float massUsage = tr.Property<float>("MassUsage").Value;
                    float massCap = tr.Property<float>("MassCapacity").Value;
                    ___cachedTilesPerDay = TilesPerDayCalculator.ApproxTilesPerDayLeftAfterTradeableTransfer(
                        ___playerCaravanAllPawnsAndItems, ___cachedTradeables, massUsage, massCap, owc.Tile, PlanetTile.Invalid, false, sb);
                    ___cachedTilesPerDayExplanation = sb.ToString();
                }
                __result = ___cachedTilesPerDay;
                return false;
            }
        }
    }
}
