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
        public const int ChunkSize = 50, Slots = 15, WindowSize = ChunkSize * Slots;
        public const int CellsPerTile = 250;
        public const float PolarLatitude = 85f;
        static readonly ConditionalWeakTable<World, GlobalGrid> worlds = new ConditionalWeakTable<World, GlobalGrid>();
        public static GlobalGrid Current => worlds.GetValue(Find.World, w => new GlobalGrid(w));
        public readonly int CircumferenceChunks, LatitudeChunks, Seed;
        public int CircumferenceCells => CircumferenceChunks * ChunkSize;
        public int LatitudeCells => LatitudeChunks * ChunkSize;
        public int SouthPoleRow => Mathf.CeilToInt((90f - PolarLatitude) / 180f * LatitudeChunks);
        public int NorthPoleRow => LatitudeChunks - SouthPoleRow - 1;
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
            CircumferenceChunks = Math.Max(30, Mathf.RoundToInt(Mathf.Sqrt(Mathf.PI * grid.TilesCount) * CellsPerTile / ChunkSize));
            LatitudeChunks = (CircumferenceChunks + 1) / 2;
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

        static Vector3 Direction(float longitude, float latitude)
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
        public static IntVec3 SlotOf(int cx, int cz) => new IntVec3(Mod(cx, Slots), 0, Mod(cz, Slots));
        public static CellRect SlotRect(int cx, int cz)
        {
            var slot = SlotOf(cx, cz);
            return new CellRect(slot.x * ChunkSize, slot.z * ChunkSize, ChunkSize, ChunkSize);
        }
        public Vector2 LongLatOfCell(float x, float z) => new Vector2(Mathf.Repeat(x, CircumferenceCells) * 360f / CircumferenceCells - 180f, z * 180f / LatitudeCells - 90f);
        public Vector2 CellOfLongLat(float longitude, float latitude) => new Vector2(Mathf.Repeat(longitude + 180f, 360f) * CircumferenceCells / 360f, (latitude + 90f) * LatitudeCells / 180f);
        public Vector2 CellOfTile(PlanetTile tile)
        {
            var ll = grid.LongLatOf(tile);
            return CellOfLongLat(ll.x, ll.y);
        }
        public bool IsPolar(int cz) => cz < SouthPoleRow || cz > NorthPoleRow;
        public int TileAtChunk(int cx, int cz) => TileAtCell(cx * (float)ChunkSize + 25, cz * (float)ChunkSize + 25);
        public int TileAtCell(float x, float z)
        {
            Vector2 ll = LongLatOfCell(x, Mathf.Clamp(z, 0, LatitudeCells));
            int rx = Mod(Mathf.FloorToInt((ll.x + 180f) / 360f * rasterWidth), rasterWidth);
            int rz = Mathf.Clamp(Mathf.FloorToInt((ll.y + 90f) / 180f * rasterHeight), 0, rasterHeight - 1);
            return Nearest(Direction(ll.x, ll.y), raster[rz * rasterWidth + rx]);
        }
    }
}
