using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    public class FloatMenuOptionProvider_TownTrade : FloatMenuOptionProvider
    {
        protected override bool Drafted => true;
        protected override bool Undrafted => true;
        protected override bool Multiselect => false;

        public override IEnumerable<FloatMenuOption> GetOptionsFor(Pawn clickedPawn, FloatMenuContext context)
        {
            var pawn = context.FirstSelectedPawn;
            if (pawn?.Map == null || clickedPawn?.Map != pawn.Map || clickedPawn.Downed ||
                !pawn.CanReach(clickedPawn, PathEndMode.Touch, Danger.Deadly)) yield break;
            var d = TownTrade.Visit(pawn);
            if (d?.TraderId != clickedPawn.thingIDNumber || clickedPawn.Faction != d.Settlement.Faction) yield break;
            foreach (var option in TownTrade.Options(pawn, d)) yield return option;
        }
    }

    static class TownTrade
    {
        // Inspired by RimExodus SeamlessShadowCaravan.cs and SeamlessSettlementTalk.cs.
        // Menu closures retain this view. Never register it or transfer ownership of spawned pawns.
        sealed class VisitParty : Caravan
        {
            internal Settlement Town;
        }

        internal static Destination Visit(Pawn p)
        {
            if (p?.Map == null || !p.IsFreeColonist || p.IsSlave || OpenWorldCaravan.IsMember(p) ||
                p.Map.GetComponent<Window>() is not { Initialized: true } w) return null;
            return Destinations.Current.At(Windows.Chunk(w, p)).FirstOrDefault(d => d.Discovered && d.Settlement?.Spawned == true);
        }

        static IEnumerable<Pawn> Members(Pawn pawn, Destination d) =>
            pawn.Map.mapPawns.FreeColonistsSpawned.Where(p => Visit(p) == d);

        [HarmonyPatch(typeof(Pawn), nameof(Pawn.ShouldShowQuestionMark))]
        static class TraderMarker
        {
            static void Postfix(Pawn __instance, ref bool __result)
            {
                if (__result || __instance.Downed || __instance.Faction == null || __instance.Faction == Faction.OfPlayer ||
                    __instance.Map?.GetComponent<Window>() is not { Initialized: true } w) return;
                __result = Destinations.Current.At(Windows.Chunk(w, __instance)).Any(d => d.Discovered &&
                    d.TraderId == __instance.thingIDNumber && d.Settlement?.Faction == __instance.Faction);
            }
        }

        // ThingOwner.Contains checks holdingOwner, which stays untouched on the map.
        [HarmonyPatch(typeof(Caravan), nameof(Caravan.IsOwner))]
        static class PartyOwner
        {
            static bool Prefix(Caravan __instance, Pawn p, ref bool __result)
            {
                if (__instance is not VisitParty party) return true;
                __result = party.PawnsListForReading.Contains(p) && CaravanUtility.IsOwner(p, party.Faction);
                return false;
            }
        }

        [HarmonyPatch(typeof(CaravanVisitUtility), nameof(CaravanVisitUtility.SettlementVisitedNow))]
        static class Visiting
        {
            static bool Prefix(Caravan caravan, ref Settlement __result)
            {
                if (caravan is not VisitParty party) return true;
                __result = party.Town.Visitable ? party.Town : null;
                return false;
            }
        }

        internal static IEnumerable<FloatMenuOption> Options(Pawn pawn, Destination d)
        {
            var s = d.Settlement;
            var party = new VisitParty { def = WorldObjectDefOf.Caravan, Town = s, Tile = s.Tile };
            party.SetFaction(Faction.OfPlayer);
            party.PawnsListForReading.AddRange(Members(pawn, d));
            foreach (var command in s.GetCaravanGizmos(party).OfType<Command>())
            {
                if (command.icon == Settlement.AttackCommand) continue;
                yield return new FloatMenuOption(command.LabelCap + (command.Disabled ? $" ({command.disabledReason})" : ""),
                    command.Disabled ? null : () => { if (Visit(pawn) == d) command.ProcessInput(UnityEngine.Event.current); });
            }
            // Vanilla arrival options start world travel. Their local equivalents are commands above.
            string[] travel = { "AttackSettlement".Translate(s.Label), "VisitSettlement".Translate(s.Label),
                "EnterMap".Translate(s.Label), "TradeWith".Translate(s.Label), "OfferGifts".Translate() };
            foreach (var option in s.GetFloatMenuOptions(party))
                if (!travel.Any(t => option.Label.StartsWith(t, StringComparison.OrdinalIgnoreCase))) yield return option;
        }

        // Inventory and delivery adapted from RimExodus Patches_SettlementTrade.cs.
        [HarmonyPatch(typeof(Settlement_TraderTracker), nameof(Settlement_TraderTracker.ColonyThingsWillingToBuy))]
        static class Inventory
        {
            static bool Prefix(Settlement_TraderTracker __instance, Pawn playerNegotiator, ref IEnumerable<Thing> __result)
            {
                var d = Visit(playerNegotiator);
                if (d?.Settlement != __instance.settlement) return true;
                __result = Members(playerNegotiator, d).SelectMany(p => p.inventory.innerContainer).Where(t => t is not Pawn);
                return false;
            }
        }

        [HarmonyPatch(typeof(TradeDeal), "InSellablePosition")]
        static class Sellable
        {
            static bool Prefix(Thing t, ref string reason, ref bool __result)
            {
                if (TradeSession.trader is not Settlement s || t.ParentHolder is not Pawn_InventoryTracker inventory) return true;
                // On-map negotiators are spawned, so vanilla applies the stockpile
                // position check even to cargo returned by the caravan trade list.
                var caravan = OpenWorldCaravan.ForPawn(TradeSession.playerNegotiator);
                if (caravan != null)
                {
                    if (!caravan.Members.Contains(inventory.pawn)) return true;
                }
                else if (Visit(TradeSession.playerNegotiator)?.Settlement != s || Visit(inventory.pawn)?.Settlement != s) return true;
                reason = null;
                __result = t is not Pawn;
                return false;
            }
        }

        [HarmonyPatch(typeof(Settlement_TraderTracker), nameof(Settlement_TraderTracker.GiveSoldThingToPlayer))]
        static class Delivery
        {
            static bool Prefix(Settlement_TraderTracker __instance, Thing toGive, int countToGive, Pawn playerNegotiator)
            {
                if (Visit(playerNegotiator)?.Settlement != __instance.settlement) return true;
                var bought = toGive.SplitOff(countToGive);
                bought.PreTraded(TradeAction.PlayerBuys, playerNegotiator, __instance.settlement);
                if (bought is Pawn || !playerNegotiator.inventory.innerContainer.TryAdd(bought))
                    GenPlace.TryPlaceThing(bought, playerNegotiator.Position, playerNegotiator.Map, ThingPlaceMode.Near);
                return false;
            }
        }
    }
}
