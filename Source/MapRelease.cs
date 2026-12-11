using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;

namespace OpenWorld
{
    /// <summary>
    /// Vanilla caches that outlive a removed map and keep it (about 1.5 GB for a 750² window) reachable.
    /// Vanilla rarely removes a map; Open World removes one on every close, merge and fast travel.
    /// </summary>
    [HarmonyPatch(typeof(Game), nameof(Game.DeinitAndRemoveMap))]
    static class Patch_ReleaseRemovedMap
    {
        static readonly AccessTools.FieldRef<WorkGiver_TakeToPen, Dictionary<Map, AnimalPenBalanceCalculator>> penCalculators =
            AccessTools.FieldRefAccess<WorkGiver_TakeToPen, Dictionary<Map, AnimalPenBalanceCalculator>>("balanceCalculatorsCached");
        static readonly AccessTools.FieldRef<WorkGiver_TakeToPen, Pawn> penPawn =
            AccessTools.FieldRefAccess<WorkGiver_TakeToPen, Pawn>("balanceCalculatorsCachedForPawn");
        static readonly AccessTools.FieldRef<WorkGiver_TakeToPen, int> penTick =
            AccessTools.FieldRefAccess<WorkGiver_TakeToPen, int>("balanceCalculatorsCachedTick");

        static void Postfix(Map map)
        {
            foreach (var def in DefDatabase<WorkGiverDef>.AllDefsListForReading)
                if (def.Worker is WorkGiver_TakeToPen pen)
                {
                    penCalculators(pen).Remove(map);
                    penPawn(pen) = null; penTick(pen) = -1; // rebuilt on next use
                }
        }
    }
}
