using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    // Coordinates are global cells, with (0, 0) at longitude -180 / latitude -90.
    public sealed class GlobalGrid
    {
        public const int ChunkSize = 50;
        public const int CellsPerTile = 250;
        public const float PolarLatitude = 85f;
        static readonly ConditionalWeakTable<World, GlobalGrid> worlds = new ConditionalWeakTable<World, GlobalGrid>();
        public static GlobalGrid Current => worlds.GetValue(Find.World, w => new GlobalGrid(w));
        public readonly int CircumferenceChunks, LatitudeChunks, Seed;
        public int CircumferenceCells => CircumferenceChunks * ChunkSize;
        public int LatitudeCells => LatitudeChunks * ChunkSize;
        public int SouthPoleRow => SouthPoleRowFor(LatitudeChunks);
        public int NorthPoleRow => NorthPoleRowFor(LatitudeChunks);
        internal static int SouthPoleRowFor(int latChunks) => Mathf.CeilToInt((90f - PolarLatitude) / 180f * latChunks);
        internal static int NorthPoleRowFor(int latChunks) => latChunks - SouthPoleRowFor(latChunks) - 1;
        internal static (int circChunks, int latChunks) ChunkDimensions(int tilesCount)
        {
            int circ = Math.Max(30, Mathf.RoundToInt(Mathf.Sqrt(Mathf.PI * tilesCount) * CellsPerTile / ChunkSize));
            return (circ, (circ + 1) / 2);
        }
        readonly WorldGrid grid;
        readonly Vector3[] centers;
        readonly int[][] neighbors;
        readonly int[] raster;
        readonly int rasterWidth, rasterHeight;

        GlobalGrid(World world)
        {
            grid = world.grid;
            Seed = world.info.Seed;
            // Equal-area tile spacing measured at the equator, rounded to whole chunks.
            (CircumferenceChunks, LatitudeChunks) = ChunkDimensions(grid.TilesCount);
            centers = new Vector3[grid.TilesCount];
            neighbors = new int[centers.Length][];
            var adjacent = new List<PlanetTile>();
            for (int i = 0; i < centers.Length; i++)
            {
                centers[i] = grid.GetTileCenter(i).normalized;
                grid.GetTileNeighbors(i, adjacent);
                neighbors[i] = adjacent.ConvertAll(t => t.tileId).ToArray();
            }
            // Two raster samples per nominal tile. Exact neighbor descent below removes raster quantization.
            rasterWidth = Math.Max(60, CircumferenceCells / (CellsPerTile / 2));
            rasterHeight = rasterWidth / 2;
            raster = new int[rasterWidth * rasterHeight];
            int tile = 0;
            for (int z = 0; z < rasterHeight; z++)
                for (int x = 0; x < rasterWidth; x++)
                {
                    tile = Nearest(Direction((x + 0.5f) * 360f / rasterWidth - 180f, (z + 0.5f) * 180f / rasterHeight - 90f), tile);
                    raster[z * rasterWidth + x] = tile;
                }
            Log.Message($"[OpenWorld] grid {CircumferenceChunks}x{LatitudeChunks} chunks; tile raster {rasterWidth}x{rasterHeight}");
        }

        internal static Vector3 Direction(float longitude, float latitude)
        {
            float lon = longitude * Mathf.Deg2Rad, lat = latitude * Mathf.Deg2Rad;
            return new Vector3(Mathf.Sin(lon) * Mathf.Cos(lat), Mathf.Sin(lat), -Mathf.Cos(lon) * Mathf.Cos(lat));
        }

        int Nearest(Vector3 point, int tile)
        {
            while (true)
            {
                int best = tile;
                float dot = Vector3.Dot(point, centers[tile]);
                foreach (int n in neighbors[tile])
                {
                    float next = Vector3.Dot(point, centers[n]);
                    if (next > dot) { best = n; dot = next; }
                }
                if (best == tile) return tile;
                tile = best;
            }
        }

        public static int Mod(int n, int size) => (n % size + size) % size;
        public static int FloorDiv(int n, int size) => (n - Mod(n, size)) / size;
        internal static Vector2 LongLatOfCell(float x, float z, int circCells, int latCells) => new Vector2(Mathf.Repeat(x, circCells) * 360f / circCells - 180f, z * 180f / latCells - 90f);
        internal static Vector2 CellOfLongLat(float longitude, float latitude, int circCells, int latCells) => new Vector2(Mathf.Repeat(longitude + 180f, 360f) * circCells / 360f, (latitude + 90f) * latCells / 180f);
        public Vector2 LongLatOfCell(float x, float z) => LongLatOfCell(x, z, CircumferenceCells, LatitudeCells);
        public Vector3 DirectionOfCell(float x, float z) { var ll = LongLatOfCell(x, z); return Direction(ll.x, ll.y); }
        public Vector2 CellOfLongLat(float longitude, float latitude) => CellOfLongLat(longitude, latitude, CircumferenceCells, LatitudeCells);
        public Vector2 CellOfTile(PlanetTile tile)
        {
            var ll = grid.LongLatOf(tile);
            return CellOfLongLat(ll.x, ll.y);
        }
        public bool IsPolar(int cz) => cz < SouthPoleRow || cz > NorthPoleRow;
        public int TileAtChunk(int cx, int cz) => TileAtCell(cx * (float)ChunkSize + 25, cz * (float)ChunkSize + 25);
        readonly Dictionary<int, Vector3[]> biomeBorderNormals = new Dictionary<int, Vector3[]>();

        internal float CellsToBiomeBorder(float x, float z, int tile, RimWorld.BiomeDef biome)
        {
            if (!biomeBorderNormals.TryGetValue(tile, out var unitNormals))
            {
                List<Vector3> list = null;
                foreach (int n in neighbors[tile])
                    if (Find.WorldGrid[n].PrimaryBiome != biome)
                        (list ??= new List<Vector3>()).Add((centers[tile] - centers[n]).normalized);
                unitNormals = list?.ToArray() ?? Array.Empty<Vector3>();
                biomeBorderNormals[tile] = unitNormals;
            }
            if (unitNormals.Length == 0) return float.MaxValue;
            var point = DirectionOfCell(x, Mathf.Clamp(z, 0, LatitudeCells));
            float best = float.MaxValue;
            for (int i = 0; i < unitNormals.Length; i++)
                best = Math.Min(best, Vector3.Dot(point, unitNormals[i]));
            return best * CircumferenceCells / (2 * Mathf.PI);
        }
        public int TileAtCell(float x, float z)
        {
            Vector2 ll = LongLatOfCell(x, Mathf.Clamp(z, 0, LatitudeCells));
            int rx = Mod(Mathf.FloorToInt((ll.x + 180f) / 360f * rasterWidth), rasterWidth);
            int rz = Mathf.Clamp(Mathf.FloorToInt((ll.y + 90f) / 180f * rasterHeight), 0, rasterHeight - 1);
            return Nearest(Direction(ll.x, ll.y), raster[rz * rasterWidth + rx]);
        }
    }
}
