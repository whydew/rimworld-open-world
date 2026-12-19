using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Verse;

namespace OpenWorld.Perf
{
    /// <summary>
    /// Wild plant cover per biome, logged once after map generation so Open World chunks can be compared with a vanilla
    /// map on the same seed and biome (docs/plant-density.md). Counts clear cells only: fertile, unroofed, no edifice.
    /// <c>ratio</c> is plants over vanilla's desired count (min(fertility² × biome density × tile factor, 1)), which
    /// cancels the tile-to-tile density factors that differ between the vanilla map and the window's chunks.
    /// </summary>
    public static class PlantCensus
    {
        /// <summary>Off by default: a whole-map scan in the first frame would count in the baseline perf run.</summary>
        public static bool Enabled => GenCommandLine.CommandLineArgPassed("openWorldPlantCensus");

        sealed class Group
        {
            public readonly HashSet<int> Tiles = new HashSet<int>();
            public int Eligible, Plants;
            public float Desired;
            public readonly Dictionary<TerrainDef, int[]> Terrains = new Dictionary<TerrainDef, int[]>();
        }

        /// <param name="areas">Map rects with the world tile each cell was generated from.</param>
        public static void Log(Map map, string label, IEnumerable<(CellRect rect, Func<IntVec3, int> tileAt)> areas)
        {
            if (!Enabled) return;
            var groups = new Dictionary<string, Group>();
            foreach (var (rect, tileAt) in areas)
            {
                foreach (var c in rect.ClipInsideMap(map))
                {
                    int tileId = tileAt(c);
                    var tile = Find.WorldGrid[tileId];
                    var biome = tile?.PrimaryBiome;
                    if (biome == null) continue;
                    if (!groups.TryGetValue(biome.defName, out var g)) groups[biome.defName] = g = new Group();
                    g.Tiles.Add(tileId);
                    float factor = biome.plantDensity * tile.PlantDensityFactor;
                    float fertility = map.fertilityGrid.FertilityAt(c);
                    if (fertility <= 0f || c.Roofed(map) || c.GetEdifice(map) != null) continue;
                    bool plant = c.GetPlant(map) != null;
                    g.Eligible++;
                    g.Desired += Mathf.Min(fertility * fertility * factor, 1f);
                    if (plant) g.Plants++;
                    var terrain = c.GetTerrain(map);
                    if (!g.Terrains.TryGetValue(terrain, out var counts)) g.Terrains[terrain] = counts = new int[2];
                    counts[0]++;
                    if (plant) counts[1]++;
                }
            }
            foreach (var pair in groups.Where(p => p.Value.Eligible >= 2500).OrderByDescending(p => p.Value.Eligible))
            {
                var g = pair.Value;
                string terrains = string.Join(",", g.Terrains.OrderByDescending(t => t.Value[0]).Take(4).Select(t => $"{t.Key.defName}:{t.Value[1]}/{t.Value[0]}"));
                Verse.Log.Message($"[OWTEST] INFO: plants census={label} biome={pair.Key} tiles={g.Tiles.Count} eligible={g.Eligible} plants={g.Plants} " +
                    $"desired={g.Desired:F0} cover={(float)g.Plants / g.Eligible:F4} ratio={(g.Desired > 0 ? g.Plants / g.Desired : 0f):F4} terrains={terrains}");
            }
        }
    }
}
