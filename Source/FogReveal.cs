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
            var queue = new Queue<IntVec3>();
            var visited = new HashSet<IntVec3>();
            bool Pass(IntVec3 c) => c.InBounds(map) && map.fogGrid.IsFogged(c) && c.GetTerrain(map)?.defName != "OpenWorld_Void" &&
                c.GetEdifice(map)?.def.MakeFog != true;
            foreach (var root in roots)
                if (Pass(root) && visited.Add(root)) queue.Enqueue(root);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var neighbours = torus ? new Cylinder.Neighbours(map) : default;
            while (queue.Count > 0)
            {
                var c = queue.Dequeue();
                map.fogGrid.Unfog(c);
                foreach (var thing in c.GetThingList(map))
                    if (thing is Pawn pawn) pawn.mindState.Active = true;
                foreach (var d in GenAdj.CardinalDirections)
                {
                    var next = torus ? neighbours.Step(c, d) : c + d;
                    if (Pass(next) && visited.Add(next)) queue.Enqueue(next);
                }
                foreach (var d in GenAdj.AdjacentCells)
                {
                    var next = torus ? neighbours.Step(c, d) : c + d;
                    if (next.InBounds(map) && map.fogGrid.IsFogged(next) && next.GetEdifice(map)?.def.MakeFog == true)
                        map.fogGrid.Unfog(next);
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
