using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace OpenWorld
{
    /// <summary>
    /// Vanilla scatters ore into rock anywhere on a 250x250 map, so even a flat start has some. A 50-cell chunk on flat
    /// ground often has no rock and so no ore. This step gives the start area (vanilla's map size around the start) at
    /// least a few lumps of every ore. It runs once, on the start map; the lumps are saved with their chunks.
    /// </summary>
    public sealed class GenStep_StartingMineables : GenStep
    {
        public override int SeedPart => 520913377;
        public override void Generate(Map map, GenStepParams parms)
        {
            var w = map.GetComponent<Window>();
            if (w?.Initialized == true) StartingMineables.TopUp(w);
        }
    }

    static class StartingMineables
    {
        /// <summary>Chunks each side of the start chunk: 5x5 chunks, vanilla's 250x250 map.</summary>
        const int Radius = 2;
        /// <summary>Open-ground lumps stay this far from the arrival spot.</summary>
        const int StartClearance = 15;

        internal static IEnumerable<ThingDef> Ores => DefDatabase<ThingDef>.AllDefsListForReading
            .Where(d => d.building != null && d.building.mineableScatterCommonality > 0);

        /// <summary>Cells of each ore the start area must have: three lumps of the common ores (steel, components), one of the rest.</summary>
        internal static int Required(ThingDef ore) =>
            (ore.building.mineableScatterCommonality >= .5f ? 3 : 1) * UnityEngine.Mathf.CeilToInt(ore.building.mineableScatterLumpSizeRange.Average);

        /// <summary>The start area's cells, skipping settlement clearings.</summary>
        internal static HashSet<IntVec3> Area(Window w)
        {
            var start = w.GlobalCell(w.StartCell);
            int scx = GlobalGrid.FloorDiv(start.x, GlobalGrid.ChunkSize), scz = GlobalGrid.FloorDiv(start.z, GlobalGrid.ChunkSize);
            var cells = new HashSet<IntVec3>();
            for (int cz = scz - Radius; cz <= scz + Radius; cz++)
                for (int cx = scx - Radius; cx <= scx + Radius; cx++)
                {
                    if (!w.Owns(cx, cz) || GlobalGrid.Current.IsPolar(cz)) continue;
                    var rect = w.SlotRect(cx, cz);
                    if (Settlements.Clearing(cx, cz, rect).HasValue) continue;
                    cells.UnionWith(rect.Cells);
                }
            return cells;
        }

        internal static Dictionary<ThingDef, int> Census(Map map, IEnumerable<IntVec3> area)
        {
            var counts = Ores.ToDictionary(d => d, _ => 0);
            foreach (var c in area)
                if (c.GetEdifice(map) is { } b && counts.ContainsKey(b.def)) counts[b.def]++;
            return counts;
        }

        internal static void TopUp(Window w)
        {
            var map = w.map;
            var area = Area(w);
            if (area.Count == 0) return;
            var counts = Census(map, area);
            var rock = area.Where(c => c.GetEdifice(map)?.def.IsNonResourceNaturalRock == true).ToList();
            var ground = area.Where(c => Open(map, c) && c.DistanceToSquared(w.StartCell) > StartClearance * StartClearance).ToList();
            var added = new List<string>();
            foreach (var ore in counts.Keys.ToList())
            {
                int lumps = 0;
                // Bounded: the area may be all water. Rock comes first; scattered boulders only fit small lumps, so later tries use open ground.
                for (int attempt = 0; counts[ore] < Required(ore) && attempt < 12; attempt++)
                {
                    bool inRock = attempt < 6 && rock.Count > 0;
                    int placed = Place(map, ore, area, inRock ? rock : ground, inRock);
                    if (placed > 0) { counts[ore] += placed; lumps++; }
                }
                if (lumps > 0) added.Add($"{ore.defName}+{lumps}");
            }
            if (SelfTest.Enabled)
                SelfTest.Info($"mineables: start area {area.Count} cells, added {(added.Count == 0 ? "none" : string.Join(" ", added))}; " +
                    string.Join(" ", counts.Select(c => $"{c.Key.defName}={c.Value}/{Required(c.Key)}")));
        }

        /// <summary>Ground an ore lump can cover: dry, buildable, holding nothing but plants.</summary>
        static bool Open(Map map, IntVec3 c) =>
            !c.GetTerrain(map).IsWater && c.GetTerrain(map).affordances.Contains(TerrainAffordanceDefOf.Heavy) && !c.Roofed(map)
            && c.GetThingList(map).All(t => t is Plant);

        /// <summary>One lump grown from a random cell of the pool, over rock or open ground. Returns the cells placed.</summary>
        static int Place(Map map, ThingDef ore, HashSet<IntVec3> area, List<IntVec3> pool, bool inRock)
        {
            int size = ore.building.mineableScatterLumpSizeRange.RandomInRange;
            if (pool.Count == 0) return 0;
            var seed = pool.RandomElement();
            var cells = GridShapeMaker.IrregularLump(seed, map, size, c => area.Contains(c) &&
                (inRock ? c.GetEdifice(map)?.def.IsNonResourceNaturalRock == true : Open(map, c)));
            foreach (var c in cells)
            {
                foreach (var t in c.GetThingList(map).ToList())
                {
                    // Destroyed rock leaves rough-hewn floor unless told not to; the ore should sit on the rock's own floor.
                    if (t is Building b) b.canChangeTerrainOnDestroyed = false;
                    t.Destroy(DestroyMode.Vanish);
                }
                GenSpawn.Spawn(ore, c, map);
            }
            pool.RemoveAll(new HashSet<IntVec3>(cells).Contains);
            return cells.Count;
        }
    }
}
