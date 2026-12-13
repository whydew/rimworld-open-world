using System;
using HarmonyLib;
using Verse;

namespace OpenWorld
{
    // GetComp<T> checks this on misses. Reading the runtime type flags directly
    // avoids taking the shared GenTypes dictionary lock on every lookup.
    [HarmonyPatch(typeof(GenTypes), nameof(GenTypes.IsSealedWithCache))]
    static class Patch_SealedType
    {
        static bool Prefix(Type type, ref bool __result)
        {
            __result = type.IsSealed;
            return false;
        }
    }

    // HealthTick copies the hediff list before ticking and checking removals.
    // Both loops are empty for healthy pawns. Each nonempty call clears its
    // own scratch lists before use. HealthTickInterval still runs as usual.
    [HarmonyPatch(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.HealthTick))]
    static class Patch_EmptyHealthTick
    {
        static bool Prefix(Pawn_HealthTracker __instance) => __instance.hediffSet.hediffs.Count != 0;
    }
}
