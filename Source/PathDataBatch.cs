using System.Collections.Generic;
using HarmonyLib;
using Verse;

namespace OpenWorld
{
    // Vanilla updates path data per changed cell (~7 us each), but recomputes a whole 750x750 window in ~80 ms.
    // Chunk loads, handovers and splits change tens of thousands of cells at once (212,500 cost 1.4 s in one tick),
    // so large batches on window maps take the full recompute instead.
    [HarmonyPatch(typeof(PathFinderMapData), nameof(PathFinderMapData.GatherData))]
    static class Patch_BatchedPathData
    {
        const int FullRecomputeCells = 12000;
        static bool Prefix(Map ___map, ref int ___lastGatherTick, List<IntVec3> ___cellDeltas,
            List<CellRect> ___cellRectDeltas, HashSet<IntVec3> ___cellDeltaSet, List<IPathFinderDataSource> ___sources,
            IEnumerable<PathRequest> requests, ref bool __result)
        {
            if (___lastGatherTick < 0 || ___lastGatherTick == GenTicks.TicksGame || !Windows.IsWindow(___map)) return true;
            int cells = ___cellDeltas.Count;
            // Avoid dispatching a parallel loop for a handful of changed cells.
            // Request-dependent sources must still run even with zero deltas.
            if (cells <= 16 && ___cellRectDeltas.Count == 0)
            {
                bool changed = cells != 0;
                foreach (var source in ___sources)
                    changed |= source.UpdateIncrementally(requests, ___cellDeltas);
                ___cellDeltas.Clear();
                ___cellDeltaSet.Clear();
                ___lastGatherTick = GenTicks.TicksGame;
                __result = changed;
                return false;
            }
            for (int i = 0; i < ___cellRectDeltas.Count && cells <= FullRecomputeCells; i++) cells += ___cellRectDeltas[i].Area;
            if (cells > FullRecomputeCells) ___lastGatherTick = -1;
            return true;
        }
    }
}
