using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace OpenWorld
{
    // A parked ship in a snapshot is deep-saved by ChunkSnapshot. Use the same
    // reference path as a spawned ship, without changing its runtime spawn state.
    [HarmonyPatch(typeof(TransportShip), nameof(TransportShip.ExposeData))]
    static class Patch_StoredTransportShip
    {
        static bool SavedElsewhere(Thing thing)
        {
            if (thing.SpawnedOrAnyParentSpawned) return true;
            if (thing.ParentHolder == null && Current.Game?.GetComponent<ChunkStore>() is { } store)
                foreach (var snapshot in store.Snapshots)
                    if (snapshot.Things.Contains(thing)) return true;
            return false;
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var getter = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.SpawnedOrAnyParentSpawned));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(getter))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(Patch_StoredTransportShip), nameof(SavedElsewhere));
                }
                yield return instruction;
            }
        }
    }
}
