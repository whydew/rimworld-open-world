using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace OpenWorld
{
    public static class CaravanEvents
    {
        public static List<Pawn> SpawnAroundCaravan(OpenWorldCaravan owc, List<Pawn> pawns, bool unfog = true)
        {
            var spawned = new List<Pawn>();
            var w = owc?.LiveWindow;
            if (w == null || pawns == null || pawns.Count == 0) return spawned;

            var map = w.map;
            var leadPawn = owc.Members.FirstOrDefault(p => p != null && p.Spawned && p.Map == map && !p.Dead && !p.Downed)
                ?? owc.Members.FirstOrDefault(p => p != null && p.Spawned && p.Map == map);
            if (leadPawn == null) return spawned;

            var centerGlobal = w.GlobalCell(leadPawn.Position);
            IntVec3 origin = FindSpawnOrigin(w, leadPawn, centerGlobal);
            if (!origin.IsValid) origin = leadPawn.Position;

            foreach (var p in pawns)
            {
                if (p == null || p.Dead) continue;
                var cell = CellFinder.RandomClosewalkCellNear(origin, map, 6, c =>
                {
                    if (!c.InBounds(map) || !c.Standable(map) || c.GetEdifice(map) != null) return false;
                    int slot = c.z / 50 * w.Slots + c.x / 50;
                    return w.Owned.Count == 0 || (w.Owned[slot] && !w.Pending.Contains(slot));
                });
                if (!cell.IsValid) cell = origin;
                if (p.IsWorldPawn()) Find.WorldPawns.RemovePawn(p);
                GenSpawn.Spawn(p, cell, map, Rot4.Random);
                if (unfog && p.Spawned) FloodFillerFog.FloodUnfog(p.Position, map);
                spawned.Add(p);
            }
            return spawned;
        }

        static IntVec3 FindSpawnOrigin(Window w, Pawn leadPawn, IntVec3 centerGlobal)
        {
            var map = w.map;
            int circ = GlobalGrid.Current.CircumferenceCells;
            foreach (var (minR, maxR) in new[] { (22, 38), (12, 46), (6, 55) })
            {
                for (int attempt = 0; attempt < 40; attempt++)
                {
                    float angle = Rand.Range(0f, Mathf.PI * 2f);
                    float radius = Rand.Range(minR, maxR);
                    int gx = GlobalGrid.Mod(centerGlobal.x + Mathf.RoundToInt(Mathf.Cos(angle) * radius), circ);
                    int gz = centerGlobal.z + Mathf.RoundToInt(Mathf.Sin(angle) * radius);
                    int cx = GlobalGrid.FloorDiv(gx, 50), cz = GlobalGrid.FloorDiv(gz, 50);
                    int wx = w.OriginX + GlobalGrid.Mod(cx - w.OriginX, GlobalGrid.Current.CircumferenceChunks);
                    if (!w.Owns(wx, cz) || w.Pending.Contains(w.SlotIndex(wx, cz))) continue;
                    var local = w.LocalCell(new IntVec3(wx * 50 + GlobalGrid.Mod(gx, 50), 0, gz));
                    if (local.InBounds(map) && local.Standable(map) && local.GetEdifice(map) == null &&
                        leadPawn.CanReach(local, PathEndMode.Touch, Danger.Deadly))
                        return local;
                }
            }
            return IntVec3.Invalid;
        }

        [HarmonyPatch(typeof(Storyteller), nameof(Storyteller.AllIncidentTargets), MethodType.Getter)]
        static class StorytellerTargets
        {
            static void Postfix(List<IIncidentTarget> __result)
            {
                foreach (var owc in OpenWorldCaravan.All)
                    if (owc.LiveWindow != null && owc.Members.Any(p => p != null && p.Spawned && CaravanUtility.IsOwner(p, Faction.OfPlayer)))
                        __result.Add(owc);
            }
        }

        [HarmonyPatch(typeof(IncidentWorker_Ambush))]
        static class Patch_Ambush
        {
            static readonly MethodInfo generatePawns = AccessTools.Method(typeof(IncidentWorker_Ambush), "GeneratePawns");
            static readonly MethodInfo postProcess = AccessTools.Method(typeof(IncidentWorker_Ambush), "PostProcessGeneratedPawnsAfterSpawning");
            static readonly MethodInfo createLordJob = AccessTools.Method(typeof(IncidentWorker_Ambush), "CreateLordJob");
            static readonly MethodInfo getLetterLabel = AccessTools.Method(typeof(IncidentWorker_Ambush), "GetLetterLabel");
            static readonly MethodInfo getLetterText = AccessTools.Method(typeof(IncidentWorker_Ambush), "GetLetterText");
            static readonly MethodInfo getLetterDef = AccessTools.Method(typeof(IncidentWorker_Ambush), "GetLetterDef");
            static readonly MethodInfo getRelatedText = AccessTools.Method(typeof(IncidentWorker_Ambush), "GetRelatedPawnsInfoLetterText");

            [HarmonyPatch("CanFireNowSub")]
            [HarmonyPrefix]
            static bool CanFirePrefix(IncidentWorker_Ambush __instance, IncidentParms parms, ref bool __result)
            {
                if (parms.target is not OpenWorldCaravan owc) return true;
                if (!owc.CanFireCaravanIncident)
                {
                    __result = false;
                    return false;
                }
                if (__instance is IncidentWorker_Ambush_EnemyFaction)
                    __result = PawnGroupMakerUtility.TryGetRandomFactionForCombatPawnGroup(parms.points, out _);
                else if (__instance is IncidentWorker_Ambush_ManhunterPack)
                    __result = AggressiveAnimalIncidentUtility.TryFindAggressiveAnimalKind(parms.points * 0.75f, owc.Tile, out _) ||
                               AggressiveAnimalIncidentUtility.TryFindAggressiveAnimalKind(parms.points * 0.75f, PlanetTile.Invalid, out _);
                else
                    __result = true;
                return false;
            }

            [HarmonyPatch("TryExecuteWorker")]
            [HarmonyPrefix]
            static bool ExecutePrefix(IncidentWorker_Ambush __instance, IncidentParms parms, ref bool __result)
            {
                if (parms.target is not OpenWorldCaravan owc) return true;
                var generated = (List<Pawn>)generatePawns.Invoke(__instance, new object[] { parms });
                if (generated == null || generated.Count == 0)
                {
                    __result = false;
                    return false;
                }

                var map = owc.LiveWindow?.map;
                if (map == null)
                {
                    __result = false;
                    return false;
                }

                SpawnAroundCaravan(owc, generated);
                postProcess.Invoke(__instance, new object[] { generated });
                var lordJob = (LordJob)createLordJob.Invoke(__instance, new object[] { generated, parms });
                if (lordJob != null)
                    LordMaker.MakeNewLord(parms.faction, lordJob, map, generated);

                owc.PauseMarch("Ambush");

                string rawLabel = (string)getLetterLabel.Invoke(__instance, new object[] { generated[0], parms });
                string rawText = (string)getLetterText.Invoke(__instance, new object[] { generated[0], parms });
                // Vanilla GetLetterText reads (parms.target as Caravan)?.Name; replace fallback with our caravan name.
                string fallback = "yourCaravan".TranslateSimple();
                if (!string.IsNullOrEmpty(fallback) && !string.IsNullOrEmpty(owc.Name))
                    rawText = rawText.Replace(fallback, owc.Name);
                TaggedString letterLabel = rawLabel;
                TaggedString letterText = rawText;
                string related = (string)getRelatedText.Invoke(__instance, new object[] { parms });
                PawnRelationUtility.Notify_PawnsSeenByPlayer_Letter(generated, ref letterLabel, ref letterText, related, informEvenIfSeenBefore: true);
                var letterDef = (LetterDef)getLetterDef.Invoke(__instance, new object[] { generated[0], parms });
                Find.LetterStack.ReceiveLetter(letterLabel, letterText, letterDef, generated[0], parms.faction);

                __result = true;
                return false;
            }
        }

        [HarmonyPatch(typeof(IncidentWorker_CaravanDemand))]
        static class Patch_CaravanDemand
        {
            [HarmonyPatch("CanFireNowSub")]
            [HarmonyPrefix]
            static bool CanFirePrefix(IncidentParms parms, ref bool __result)
            {
                if (parms.target is not OpenWorldCaravan owc) return true;
                __result = owc.CanFireCaravanIncident && PawnGroupMakerUtility.TryGetRandomFactionForCombatPawnGroup(parms.points, out _);
                return false;
            }

            [HarmonyPatch("TryExecuteWorker")]
            [HarmonyPrefix]
            static bool ExecutePrefix(IncidentParms parms, ref bool __result)
            {
                if (parms.target is not OpenWorldCaravan owc) return true;
                parms.points *= Rand.Range(1f, 1.7f);
                if (!PawnGroupMakerUtility.TryGetRandomFactionForCombatPawnGroup(parms.points, out parms.faction))
                {
                    __result = false;
                    return false;
                }

                var demands = GenerateDemands(owc);
                if (demands == null || demands.Count == 0)
                {
                    __result = false;
                    return false;
                }

                var groupParms = IncidentParmsUtility.GetDefaultPawnGroupMakerParms(PawnGroupKindDefOf.Combat, parms);
                groupParms.generateFightersOnly = true;
                groupParms.dontUseSingleUseRocketLaunchers = true;
                var attackers = PawnGroupMakerUtility.GeneratePawns(groupParms).ToList();
                if (attackers.Count == 0)
                {
                    __result = false;
                    return false;
                }

                owc.EventPaused = true;
                CameraJumper.TryJumpAndSelect(owc);
                string text = "CaravanDemand".Translate(owc.Name, parms.faction.NameColored, attackers.Count, GenLabel.ThingsLabel(demands), parms.faction.def.pawnsPlural).Resolve().CapitalizeFirst();
                var node = new DiaNode(text);

                var give = new DiaOption("CaravanDemand_Give".Translate());
                give.action = () =>
                {
                    TakeDemands(owc, demands, parms.faction);
                    foreach (var a in attackers) Find.WorldPawns.PassToWorld(a);
                    owc.EventPaused = false;
                };
                give.resolveTree = true;
                node.options.Add(give);

                var fight = new DiaOption("CaravanDemand_Fight".Translate());
                fight.action = () =>
                {
                    var map = owc.LiveWindow?.map;
                    if (map != null)
                    {
                        var spawned = SpawnAroundCaravan(owc, attackers);
                        if (spawned.Count > 0)
                        {
                            LordMaker.MakeNewLord(parms.faction, new LordJob_AssaultColony(parms.faction, canKidnap: true, canTimeoutOrFlee: false), map, spawned);
                            PawnRelationUtility.Notify_PawnsSeenByPlayer_Letter_Send(spawned, "LetterRelatedPawnsGroupGeneric".Translate(Faction.OfPlayer.def.pawnsPlural), LetterDefOf.NeutralEvent, informEvenIfSeenBefore: true);
                            CameraJumper.TryJump(spawned[0]);
                        }
                    }
                    owc.EventPaused = false;
                    owc.PauseMarch("Caravan demand turned hostile");
                };
                fight.resolveTree = true;
                node.options.Add(fight);

                TaggedString title = "CaravanDemandTitle".Translate(parms.faction.Name);
                Find.WindowStack.Add(new Dialog_NodeTreeWithFactionInfo(node, parms.faction, delayInteractivity: true, radioMode: false, title));
                Find.Archive.Add(new ArchivedDialog(node.text, title, parms.faction));

                __result = true;
                return false;
            }

            static List<ThingCount> GenerateDemands(OpenWorldCaravan owc)
            {
                float roll = Rand.Value * 1.8f;
                if (roll < 0.15f)
                {
                    var d = DemandColonistOrPrisoner(owc);
                    if (d != null) return d;
                }
                if (roll < 0.30f)
                {
                    var d = DemandAnimals(owc);
                    if (d != null) return d;
                }
                var items = DemandItems(owc);
                if (items != null) return items;
                return Rand.Bool
                    ? (DemandColonistOrPrisoner(owc) ?? DemandAnimals(owc))
                    : (DemandAnimals(owc) ?? DemandColonistOrPrisoner(owc));
            }

            static List<ThingCount> DemandColonistOrPrisoner(OpenWorldCaravan owc)
            {
                var candidates = new List<Pawn>();
                var owners = owc.Members.Where(p => p != null && !p.Dead && CaravanUtility.IsOwner(p, Faction.OfPlayer)).ToList();
                if (owners.Count >= 2) candidates.AddRange(owners);
                candidates.AddRange(owc.Members.Where(p => p != null && !p.Dead && p.IsPrisoner));
                return candidates.Count > 0 ? new List<ThingCount> { new ThingCount(candidates.RandomElement(), 1) } : null;
            }

            static List<ThingCount> DemandAnimals(OpenWorldCaravan owc)
            {
                var animals = owc.Members.Where(p => p != null && !p.Dead && p.IsAnimal).OrderByDescending(p => p.MarketValue).ToList();
                if (animals.Count == 0) return null;
                int count = Rand.RangeInclusive(1, Mathf.Max(1, (int)(animals.Count * 0.6f)));
                return animals.Take(count).Select(a => new ThingCount(a, 1)).ToList();
            }

            static List<ThingCount> DemandItems(OpenWorldCaravan owc)
            {
                var pool = owc.Members.Where(p => p != null && !p.Dead)
                    .SelectMany(x => ThingOwnerUtility.GetAllThingsRecursively(x, allowUnreal: false))
                    .Where(x => x.MarketValue * x.stackCount >= 50f)
                    .Where(x => !(x.ParentHolder is Pawn_ApparelTracker && x.MarketValue < 500f))
                    .Where(x => !(x.ParentHolder is Pawn_EquipmentTracker eq && eq.pawn.kindDef.destroyGearOnDrop))
                    .ToList();
                if (pool.Count == 0) return null;
                float totalVal = pool.Sum(x => x.MarketValue * x.stackCount);
                float needed = Mathf.Clamp(Rand.Range(0.05f, 0.2f) * totalVal, 300f, 3500f);
                var result = new List<ThingCount>();
                while (needed > 50f)
                {
                    if (!pool.Where(x => x.MarketValue * x.stackCount <= needed * 2f)
                        .TryRandomElementByWeight(x => Mathf.Pow(x.MarketValue / Mathf.Max(0.01f, x.GetStatValue(StatDefOf.Mass)), 2f), out var picked))
                        return null;
                    int count = Mathf.Clamp((int)(needed / picked.MarketValue), 1, picked.stackCount);
                    needed -= picked.MarketValue * count;
                    result.Add(new ThingCount(picked, count));
                    pool.Remove(picked);
                }
                return result.Count > 0 ? result : null;
            }

            static void TakeDemands(OpenWorldCaravan owc, List<ThingCount> demands, Faction enemyFaction)
            {
                var rescuedItems = new List<Thing>();
                foreach (var tc in demands)
                {
                    if (tc.Thing is Pawn pawn)
                    {
                        owc.Members.Remove(pawn);
                        foreach (var item in ThingOwnerUtility.GetAllThingsRecursively(pawn, allowUnreal: false).ToList())
                        {
                            item.holdingOwner?.Take(item);
                            rescuedItems.Add(item);
                        }
                        if (pawn.Spawned) pawn.DeSpawn();
                        if (pawn.RaceProps.Humanlike) enemyFaction.kidnapped.Kidnap(pawn, null);
                        else if (!Find.WorldPawns.Contains(pawn)) Find.WorldPawns.PassToWorld(pawn);
                    }
                    else
                    {
                        tc.Thing.SplitOff(tc.Count).Destroy();
                    }
                }
                foreach (var item in rescuedItems)
                {
                    if (item.Destroyed) continue;
                    var holder = CaravanInventoryUtility.FindPawnToMoveInventoryTo(item, owc.Members, null);
                    if (holder == null || !holder.inventory.innerContainer.TryAdd(item)) item.Destroy();
                }
            }
        }

        [HarmonyPatch(typeof(IncidentWorker_CaravanMeeting))]
        static class Patch_CaravanMeeting
        {
            delegate bool TryFindFactionDel(IncidentWorker_CaravanMeeting instance, out Faction faction);
            static readonly MethodInfo tryFindFaction = AccessTools.Method(typeof(IncidentWorker_CaravanMeeting), "TryFindFaction");
            static readonly MethodInfo genPawns = AccessTools.Method(typeof(IncidentWorker_CaravanMeeting), "GenerateCaravanPawns");

            [HarmonyPatch("CanFireNowSub")]
            [HarmonyPrefix]
            static bool CanFirePrefix(IncidentWorker_CaravanMeeting __instance, IncidentParms parms, ref bool __result)
            {
                if (parms.target is not OpenWorldCaravan owc) return true;
                if (!owc.CanFireCaravanIncident)
                {
                    __result = false;
                    return false;
                }
                var args = new object[] { null };
                __result = (bool)tryFindFaction.Invoke(__instance, args);
                return false;
            }

            [HarmonyPatch("TryExecuteWorker")]
            [HarmonyPrefix]
            static bool ExecutePrefix(IncidentWorker_CaravanMeeting __instance, IncidentParms parms, ref bool __result)
            {
                if (parms.target is not OpenWorldCaravan owc) return true;
                var args = new object[] { null };
                if (!(bool)tryFindFaction.Invoke(__instance, args) || args[0] is not Faction faction)
                {
                    __result = false;
                    return false;
                }

                var list = (List<Pawn>)genPawns.Invoke(__instance, new object[] { faction });
                if (list == null || list.Count == 0)
                {
                    __result = false;
                    return false;
                }

                var metCaravan = CaravanMaker.MakeCaravan(list, faction, PlanetTile.Invalid, addToWorldPawnsIfNotAlready: false);
                owc.EventPaused = true;
                CameraJumper.TryJumpAndSelect(owc);

                var node = new DiaNode("CaravanMeeting".Translate(owc.Name, faction.NameColored,
                    PawnUtility.PawnKindsToLineList(metCaravan.PawnsListForReading.Select(x => x.kindDef), "  - ")).Resolve().CapitalizeFirst());

                var bestNegotiator = owc.FindNegotiator();
                if (metCaravan.CanTradeNow)
                {
                    var tradeOpt = new DiaOption("CaravanMeeting_Trade".Translate());
                    tradeOpt.action = () =>
                    {
                        Find.WindowStack.Add(new Dialog_Trade(bestNegotiator, metCaravan));
                        PawnRelationUtility.Notify_PawnsSeenByPlayer_Letter_Send(metCaravan.Goods.OfType<Pawn>(), "LetterRelatedPawnsTradingWithOtherCaravan".Translate(Faction.OfPlayer.def.pawnsPlural), LetterDefOf.NeutralEvent);
                    };
                    if (bestNegotiator == null)
                        tradeOpt.Disable("CaravanMeeting_TradeIncapable".Translate());
                    node.options.Add(tradeOpt);
                }

                var attackOpt = new DiaOption("CaravanMeeting_Attack".Translate());
                attackOpt.action = () =>
                {
                    var lead = owc.Members.FirstOrDefault(p => p != null && p.Spawned);
                    Faction.OfPlayer.TryAffectGoodwillWith(faction, Faction.OfPlayer.GoodwillToMakeHostile(faction), true, true, HistoryEventDefOf.AttackedCaravan, lead);
                    var pawnsToSpawn = metCaravan.PawnsListForReading.ToList();
                    metCaravan.RemoveAllPawns();
                    var map = owc.LiveWindow?.map;
                    if (map != null)
                    {
                        var spawned = SpawnAroundCaravan(owc, pawnsToSpawn);
                        if (spawned.Count > 0)
                        {
                            LordMaker.MakeNewLord(faction, new LordJob_DefendAttackedTraderCaravan(spawned[0].Position), map, spawned);
                            PawnRelationUtility.Notify_PawnsSeenByPlayer_Letter_Send(spawned, "LetterRelatedPawnsGroupGeneric".Translate(Faction.OfPlayer.def.pawnsPlural), LetterDefOf.NeutralEvent, informEvenIfSeenBefore: true);
                        }
                    }
                    if (!metCaravan.Destroyed) metCaravan.Destroy();
                    owc.EventPaused = false;
                    owc.PauseMarch("Attacked another caravan");
                };
                attackOpt.resolveTree = true;
                node.options.Add(attackOpt);

                var moveOnOpt = new DiaOption("CaravanMeeting_MoveOn".Translate());
                moveOnOpt.action = () =>
                {
                    foreach (var p in metCaravan.PawnsListForReading.ToList())
                        if (!p.IsWorldPawn()) Find.WorldPawns.PassToWorld(p);
                    metCaravan.RemoveAllPawns();
                    if (!metCaravan.Destroyed) metCaravan.Destroy();
                    owc.EventPaused = false;
                };
                moveOnOpt.resolveTree = true;
                node.options.Add(moveOnOpt);

                string title = "CaravanMeetingTitle".Translate(owc.Name);
                Find.WindowStack.Add(new Dialog_NodeTreeWithFactionInfo(node, faction, delayInteractivity: true, radioMode: false, title));
                Find.Archive.Add(new ArchivedDialog(node.text, title, faction));

                __result = true;
                return false;
            }
        }
    }
}
