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
        static void Prefix(Map ___map, ref int ___lastGatherTick, List<IntVec3> ___cellDeltas, List<CellRect> ___cellRectDeltas)
        {
            if (___lastGatherTick < 0 || ___lastGatherTick == GenTicks.TicksGame || ___map.GetComponent<Window>() == null) return;
            int cells = ___cellDeltas.Count;
            for (int i = 0; i < ___cellRectDeltas.Count && cells <= FullRecomputeCells; i++) cells += ___cellRectDeltas[i].Area;
            if (cells > FullRecomputeCells) ___lastGatherTick = -1;
        }
    }
}
