using System.Collections.Generic;
using Verse;

namespace OpenWorld
{
    // FloodFillerFog's cardinal flood and eight-cell wall border, yielded in small batches.
    // Keep FogGrid.Unfog's notifications; never reveal or flood through an unowned void slot.
    static class FogReveal
    {
        public static IEnumerable<bool> Steps(Map map, IEnumerable<IntVec3> roots)
        {
            bool torus = Cylinder.On(map);
            var queue = new Queue<IntVec3>(256);
            var visited = new HashSet<IntVec3>(256);
            var ci = map.cellIndices;
            var fg = map.fogGrid;
            var topGrid = map.terrainGrid.topGrid;
            var voidDef = VoidEnvironment.VoidTerrain;
            var edGrid = map.edificeGrid.InnerArray;
            var tg = map.thingGrid;

            bool Pass(IntVec3 c)
            {
                if (!ci.Contains(c)) return false;
                int idx = ci.CellToIndex(c);
                return fg.IsFogged(c) && topGrid[idx] != voidDef && edGrid[idx]?.def.MakeFog != true;
            }
            foreach (var root in roots)
                if (Pass(root) && visited.Add(root)) queue.Enqueue(root);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var neighbours = torus ? new Cylinder.Neighbours(map) : default;
            while (queue.Count > 0)
            {
                var c = queue.Dequeue();
                fg.Unfog(c);
                var list = tg.ThingsListAtFast(ci.CellToIndex(c));
                for (int i = 0; i < list.Count; i++)
                    if (list[i] is Pawn pawn) pawn.mindState.Active = true;
                for (int k = 0; k < 4; k++)
                {
                    var next = torus ? neighbours.Step(c, GenAdj.CardinalDirections[k]) : c + GenAdj.CardinalDirections[k];
                    if (Pass(next) && visited.Add(next)) queue.Enqueue(next);
                }
                for (int k = 0; k < 8; k++)
                {
                    var next = torus ? neighbours.Step(c, GenAdj.AdjacentCells[k]) : c + GenAdj.AdjacentCells[k];
                    if (ci.Contains(next) && fg.IsFogged(next) && edGrid[ci.CellToIndex(next)]?.def.MakeFog == true)
                        fg.Unfog(next);
                }
                if (timer.Elapsed.TotalMilliseconds >= 4)
                {
                    yield return true;
                    if (torus) neighbours = new Cylinder.Neighbours(map);
                    timer.Restart();
                }
            }
            if (visited.Count > 0) yield return true;
        }
    }
}
