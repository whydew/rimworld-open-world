using System;
using System.Collections.Generic;
using System.Diagnostics;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    /// <summary>
    /// The minimap's world view: the planet around the camera drawn like the world map, two pixels per chunk so tiles keep
    /// their hex shapes, with hills, rivers, roads and the world map's own icons. Views and points are in chunks from the
    /// image's south-west corner, so <see cref="Minimap.PointAt"/> works unchanged. Everything is painted on the CPU:
    /// reading textures back from the GPU crashed some drivers (#55).
    /// </summary>
    [StaticConstructorOnStartup]
    static class MinimapWorld
    {
        /// <summary>Image side in chunks: 32 tiles across.</summary>
        internal const int Chunks = 160;
        const int PixelsPerChunk = 2, Side = Chunks * PixelsPerChunk;
        const float TilePixels = (float)GlobalGrid.CellsPerTile / GlobalGrid.ChunkSize * PixelsPerChunk;
        /// <summary>Repaint centred on the camera once it is this many chunks from the image centre.</summary>
        const int Recentre = 16;

        // World map colours, measured from in-game world map screenshots where noted (maintenance/2026-12-20/minimap-world-mineables).
        static readonly Dictionary<string, Color32> BiomeColors = new()
        {
            ["TemperateForest"] = new(53, 61, 35, 255), // measured
            ["AridShrubland"] = new(106, 97, 44, 255), // measured
            ["TemperateSwamp"] = new(47, 56, 34, 255), ["TropicalRainforest"] = new(40, 60, 29, 255), ["TropicalSwamp"] = new(44, 58, 32, 255),
            ["BorealForest"] = new(44, 57, 40, 255), ["ColdBog"] = new(55, 61, 47, 255), ["Tundra"] = new(92, 95, 77, 255),
            ["Desert"] = new(142, 121, 70, 255), ["ExtremeDesert"] = new(163, 139, 92, 255),
            ["IceSheet"] = new(206, 214, 220, 255), ["SeaIce"] = new(176, 191, 203, 255), ["Ocean"] = new(29, 49, 74, 255), ["Lake"] = new(39, 67, 96, 255),
        };
        static readonly Color Space = new(.03f, .03f, .04f), Ice = new Color32(206, 214, 220, 255), Water = new Color32(29, 49, 74, 255);
        static readonly Color HillShade = new Color32(38, 36, 22, 255), Rock = new Color32(104, 108, 108, 255), River = new Color32(50, 74, 102, 255);
        static readonly Dictionary<int, Color> tileColors = new();
        static readonly HashSet<int> paintedTiles = new();
        static Texture2D texture;
        static Color32[] pixels;
        /// <summary>South-west chunk of the uploaded image, and of the one being painted.</summary>
        static int originX = int.MinValue, originZ, paintX, paintZ;
        static int nextRow = -1;
        internal static int ZoomIndex = 1;
        /// <summary>The view held still while the player drags on the image.</summary>
        internal static MinimapView? Pinned;
        internal static double BuildMilliseconds { get; private set; }
        internal static int RiverSegments { get; private set; }
        internal static int RoadSegments { get; private set; }

        /// <summary>The south-west chunk of the image, in the window's chunk frame.</summary>
        internal static (int X, int Z) Origin => (originX, originZ);

        static void CameraChunk(Window w, out float x, out float z)
        {
            CylinderRender.GetGlobalViewCenter(w, out float gx, out float gz);
            x = gx / GlobalGrid.ChunkSize; z = gz / GlobalGrid.ChunkSize;
        }

        internal static MinimapView View(Window w)
        {
            if (Pinned is { } held) return held;
            CameraChunk(w, out float x, out float z);
            float span = Chunks / MinimapSettings.Zooms[Math.Clamp(ZoomIndex, 0, MinimapSettings.Zooms.Length - 1)];
            return new MinimapView(Mathf.Clamp(x - originX - span / 2, 0, Chunks - span), Mathf.Clamp(z - originZ - span / 2, 0, Chunks - span), span);
        }

        internal static void Zoom(int steps) => ZoomIndex = Math.Clamp(ZoomIndex + steps, 0, MinimapSettings.Zooms.Length - 1);

        static Color BiomeColor(BiomeDef biome)
        {
            if (BiomeColors.TryGetValue(biome.defName, out var known)) return known;
            // A modded biome: its own ground and plants, darkened to sit with the world map's palette.
            var terrain = TerrainThreshold.TerrainAtValue(biome.terrainsByFertility, .6f) ?? TerrainDefOf.Soil;
            var ground = Color.Lerp(MinimapImage.TerrainColor(terrain), MinimapSettings.Colour(PaletteSlot.Plants), Mathf.Clamp01(biome.plantDensity) * .7f);
            return Color.Lerp(ground, Color.black, .35f);
        }

        static Color TileColor(int id)
        {
            if (tileColors.TryGetValue(id, out var color)) return color;
            var tile = Find.WorldGrid[id];
            var biome = tile.PrimaryBiome;
            color = biome != null ? BiomeColor(biome) : Water;
            if (!tile.WaterCovered)
                color = tile.hilliness switch
                {
                    Hilliness.SmallHills => Color.Lerp(color, HillShade, .22f),
                    Hilliness.LargeHills => Color.Lerp(color, HillShade, .42f),
                    Hilliness.Mountainous => Color.Lerp(color, Rock, .55f),
                    Hilliness.Impassable => Color.Lerp(color, Rock * 1.12f, .72f),
                    _ => color,
                };
            tileColors.Add(id, color);
            return color;
        }

        /// <summary>A fixed per-pixel value in [-0.5, 0.5]: the world map's textured look.</summary>
        static float Grain(int x, int z)
        {
            uint h = (uint)(x * 374761393 + z * 668265263);
            h = (h ^ (h >> 13)) * 1274126177;
            return ((h ^ (h >> 16)) & 255) / 255f - .5f;
        }

        static void PaintRow(GlobalGrid grid, int j)
        {
            float gz = (paintZ * PixelsPerChunk + j + .5f) * GlobalGrid.ChunkSize / PixelsPerChunk;
            int cz = paintZ + j / PixelsPerChunk;
            for (int i = 0; i < Side; i++)
            {
                Color color;
                if (gz < 0 || gz >= grid.LatitudeCells) color = Space;
                else if (grid.IsPolar(cz)) color = Ice;
                else
                {
                    float gx = (paintX * PixelsPerChunk + i + .5f) * GlobalGrid.ChunkSize / PixelsPerChunk;
                    int id = grid.TileAtCell(gx, gz);
                    paintedTiles.Add(id);
                    color = TileColor(id);
                }
                float k = 1 + Grain(GlobalGrid.Mod(paintX * PixelsPerChunk + i, grid.CircumferenceChunks * PixelsPerChunk), paintZ * PixelsPerChunk + j) * .14f;
                pixels[j * Side + i] = new Color(Mathf.Clamp01(color.r * k), Mathf.Clamp01(color.g * k), Mathf.Clamp01(color.b * k));
            }
        }

        /// <summary>A tile centre as a pixel of the image being painted, taking the representative nearest the image across the wrap.</summary>
        static Vector2 PixelOf(GlobalGrid grid, int tile)
        {
            var cell = grid.CellOfTile(new PlanetTile(tile, Find.WorldGrid.Surface));
            float dx = cell.x / GlobalGrid.ChunkSize - paintX - Chunks / 2f;
            dx -= Mathf.Round(dx / grid.CircumferenceChunks) * grid.CircumferenceChunks;
            return new Vector2((dx + Chunks / 2f) * PixelsPerChunk, (cell.y / GlobalGrid.ChunkSize - paintZ) * PixelsPerChunk);
        }

        static void Stamp(Vector2 from, Vector2 to, float width, Color32 color)
        {
            float radius = Mathf.Max(.5f, width / 2), length = Vector2.Distance(from, to);
            int r = Mathf.CeilToInt(radius);
            for (float t = 0; t <= length; t += .5f)
            {
                var p = Vector2.Lerp(from, to, length > 0 ? t / length : 0);
                int px = Mathf.FloorToInt(p.x), pz = Mathf.FloorToInt(p.y);
                for (int dz = -r; dz <= r; dz++)
                    for (int dx = -r; dx <= r; dx++)
                    {
                        int x = px + dx, z = pz + dz;
                        if (x < 0 || z < 0 || x >= Side || z >= Side) continue;
                        if (new Vector2(x + .5f - p.x, z + .5f - p.y).sqrMagnitude <= radius * radius) pixels[z * Side + x] = color;
                    }
            }
        }

        /// <summary>Rivers, then each road layer (outline first), from every painted tile to the midpoint of each link.</summary>
        static void PaintLinks(GlobalGrid grid)
        {
            var world = Find.WorldGrid;
            RiverSegments = RoadSegments = 0;
            foreach (int id in paintedTiles)
            {
                var rivers = world[id].Rivers;
                if (rivers == null) continue;
                var a = PixelOf(grid, id);
                RiverSegments += rivers.Count;
                foreach (var link in rivers)
                    Stamp(a, (a + PixelOf(grid, link.neighbor.tileId)) / 2, link.river.widthOnWorld * TilePixels * .5f, River);
            }
            for (int layer = 0; layer < 3; layer++)
                foreach (int id in paintedTiles)
                {
                    var roads = world[id].Roads;
                    if (roads == null) continue;
                    var a = PixelOf(grid, id);
                    foreach (var link in roads)
                    {
                        var steps = link.road.worldRenderSteps;
                        if (steps == null || layer >= steps.Count) continue;
                        if (layer == 0) RoadSegments++;
                        Stamp(a, (a + PixelOf(grid, link.neighbor.tileId)) / 2, steps[layer].width * TilePixels * .5f, steps[layer].layer.color);
                    }
                }
        }

        static void Begin(int x, int z)
        {
            texture ??= new Texture2D(Side, Side, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            pixels ??= new Color32[Side * Side];
            paintX = x; paintZ = z; nextRow = 0; paintedTiles.Clear();
        }

        /// <summary>Paints rows within the frame budget; the finished image replaces the shown one in one go.</summary>
        static void Step(double budgetMs)
        {
            var grid = GlobalGrid.Current;
            long start = Stopwatch.GetTimestamp();
            while (nextRow < Side && Stopwatch.GetElapsedTime(start).TotalMilliseconds < budgetMs) PaintRow(grid, nextRow++);
            if (nextRow < Side) return;
            PaintLinks(grid);
            texture.SetPixels32(pixels); texture.Apply(false);
            originX = paintX; originZ = paintZ; nextRow = -1;
        }

        /// <summary>The shown image (null until the first one is painted), repainting around the camera when it strays from the centre.</summary>
        internal static Texture2D Texture(Window w)
        {
            if (nextRow < 0)
            {
                CameraChunk(w, out float x, out float z);
                if (originX == int.MinValue || Mathf.Abs(x - originX - Chunks / 2) > Recentre || Mathf.Abs(z - originZ - Chunks / 2) > Recentre)
                    Begin(Mathf.FloorToInt(x) - Chunks / 2, Mathf.FloorToInt(z) - Chunks / 2);
            }
            if (nextRow >= 0) Step(MinimapImage.FrameBudgetMs);
            return originX == int.MinValue ? null : texture;
        }

        /// <summary>Paints the whole image around the camera now. Used by the self-test.</summary>
        internal static Texture2D Build(Window w)
        {
            long start = Stopwatch.GetTimestamp();
            CameraChunk(w, out float x, out float z);
            Begin(Mathf.FloorToInt(x) - Chunks / 2, Mathf.FloorToInt(z) - Chunks / 2);
            Step(double.MaxValue);
            BuildMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return texture;
        }

        internal static void Invalidate() { originX = int.MinValue; nextRow = -1; tileColors.Clear(); }

        /// <summary>The image position of a global chunk position, taking the representative nearest the image across the wrap.</summary>
        static Vector2 Offset(float cx, float cz)
        {
            int circ = GlobalGrid.Current.CircumferenceChunks;
            float dx = cx - originX - Chunks / 2f;
            dx -= Mathf.Round(dx / circ) * circ;
            return new Vector2(dx + Chunks / 2f, cz - originZ);
        }

        /// <summary>The global cell under a point of the image.</summary>
        internal static IntVec3 CellAt(MinimapView view, Rect image, Vector2 point)
        {
            float cx = originX + view.MinX + (point.x - image.x) / image.width * view.Span;
            float cz = originZ + view.MinZ + (image.yMax - point.y) / image.height * view.Span;
            return new IntVec3(Mathf.FloorToInt(cx * GlobalGrid.ChunkSize), 0, Mathf.FloorToInt(cz * GlobalGrid.ChunkSize));
        }

        /// <summary>The local cell to jump the camera to, if the global cell is in this window.</summary>
        internal static bool LocalOf(Window w, IntVec3 global, out IntVec3 local)
        {
            local = default;
            int cx = GlobalGrid.FloorDiv(global.x, GlobalGrid.ChunkSize), cz = GlobalGrid.FloorDiv(global.z, GlobalGrid.ChunkSize);
            // The image is in the window's own chunk frame, so its x needs no unwrapping.
            if (!w.Owns(cx, cz)) return false;
            local = w.LocalCell(global);
            return true;
        }

        internal static string Describe(IntVec3 global)
        {
            var grid = GlobalGrid.Current;
            string at = $"{GlobalGrid.Mod(global.x, grid.CircumferenceCells)} x {global.z}";
            if (global.z < 0 || global.z >= grid.LatitudeCells) return at;
            var tile = Find.WorldGrid[grid.TileAtCell(global.x + .5f, global.z + .5f)];
            return $"{at}  {(tile.WaterCovered ? "Ocean" : tile.PrimaryBiome.LabelCap.ToString())}";
        }

        static bool Shown(WorldObject o) =>
            o.Tile.Layer == Find.WorldGrid.Surface && o is not Caravan && !o.def.defName.StartsWith("OpenWorld_", StringComparison.Ordinal) && o.ExpandingIcon != null;

        internal static void Draw(Window w, Rect image)
        {
            var view = View(w);
            var texture = Texture(w);
            if (texture == null) return;
            GUI.DrawTextureWithTexCoords(image, texture, new Rect(view.MinX / Chunks, view.MinZ / Chunks, view.Span / Chunks, view.Span / Chunks));
            GUI.BeginGroup(image);
            var local = new Rect(0, 0, image.width, image.height);
            float scale = local.width / view.Span;
            var color = GUI.color;
            var grid = GlobalGrid.Current;
            float icon = Mathf.Clamp(TilePixels / PixelsPerChunk * scale * 1.3f, 10, 22);
            foreach (var o in Find.WorldObjects.AllWorldObjects)
            {
                if (!Shown(o)) continue;
                var cell = grid.CellOfTile(o.Tile);
                var p = Minimap.PointAt(view, local, Offset(cell.x / GlobalGrid.ChunkSize, cell.y / GlobalGrid.ChunkSize));
                if (!local.Contains(p)) continue;
                var rect = new Rect(p.x - icon / 2, p.y - icon / 2, icon, icon);
                GUI.color = o.ExpandingIconColor;
                GUI.DrawTexture(rect, o.ExpandingIcon);
                TooltipHandler.TipRegion(rect, o.Faction != null ? $"{o.LabelCap} ({o.Faction.Name})" : o.LabelCap);
            }
            foreach (var other in Windows.All)
            {
                if (!other.Initialized) continue;
                var sw = Minimap.PointAt(view, local, Offset(other.OriginX, other.OriginZ));
                var box = Minimap.CameraBox(local, new Rect(sw.x, sw.y - other.Slots * scale, other.Slots * scale, other.Slots * scale));
                GUI.color = other == w ? Color.white : new Color(1, 1, 1, .45f);
                if (box.width > 0) Widgets.DrawBox(box);
            }
            var style = MinimapSettings.Style(MarkerKind.Colonist);
            if (style.Show)
                foreach (var other in Windows.All)
                {
                    if (!other.Initialized || other.Building) continue;
                    foreach (var pawn in other.map.mapPawns.FreeColonistsSpawned)
                    {
                        var g = other.GlobalCell(pawn.Position);
                        var p = Minimap.PointAt(view, local, Offset((g.x + .5f) / GlobalGrid.ChunkSize, (g.z + .5f) / GlobalGrid.ChunkSize));
                        if (local.Contains(p)) MinimapMarkers.DrawShape(new Rect(p.x, p.y, 0, 0), style.Shape, style.Color, MinimapSettings.MarkerSize(MarkerKind.Colonist));
                    }
                }
            GUI.color = color;
            GUI.EndGroup();
        }
    }
}
