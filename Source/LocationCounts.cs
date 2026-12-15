using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld.Planet;
using Verse;

namespace OpenWorld
{
    // Both vanilla predicates ask whether a world object exists on a tile. Restrict
    // their input to occupied tiles without changing the generator's schedule or RNG.
    [HarmonyPatch]
    static class LocationCounts
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            var type = typeof(WorldComponent_LocationGenerator);
            yield return AccessTools.DeclaredMethod(type, nameof(WorldComponent_LocationGenerator.WorldComponentTick));
            yield return AccessTools.DeclaredMethod(type, "GenerateLocationForLayer", new[] { typeof(PlanetLayer) });
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase __originalMethod)
        {
            Func<List<Tile>, Predicate<Tile>, int> original = GenCollection.Count<Tile>;
            var instructions = new List<CodeInstruction>(code);
            var calls = instructions.FindAll(i => i.opcode == OpCodes.Call && original.Method.Equals(i.operand));
            // Leave unfamiliar versions alone. A different tile predicate might include empty tiles.
            if (calls.Count == 1)
                calls[0].operand = AccessTools.DeclaredMethod(typeof(LocationCounts), nameof(CountOccupied));
            else
            {
                string reason = $"location count in {__originalMethod.Name}: expected one tile count, found {calls.Count}";
                if (SelfTest.Enabled) SelfTest.Check(false, reason);
                else Log.Warning("[OpenWorld] " + reason);
            }
            return instructions;
        }

        internal static int CountOccupied(List<Tile> tiles, Predicate<Tile> matches)
        {
            var sample = ExpeditionMetrics.StartSample();
            var seen = new HashSet<int>();
            int count = 0;
            foreach (var obj in Find.WorldObjects.AllWorldObjects)
            {
                var tile = obj.Tile;
                int id = tile.tileId;
                // Tile indices repeat across planet layers. Check the layer before deduplication.
                if ((uint)id >= (uint)tiles.Count || tiles[id].tile != tile || !seen.Add(id)) continue;
                if (matches(tiles[id])) count++;
            }
            sample?.End("locationCount");
            return count;
        }
    }
}
