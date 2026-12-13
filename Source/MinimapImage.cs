using System;
using System.Collections.Generic;
using System.Diagnostics;
using RimWorld;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    /// <summary>The square of the window the minimap shows, in cells from the window origin.</summary>
    public readonly record struct MinimapView(float MinX, float MinZ, float Span);

    /// <summary>
    /// The minimap image: one pixel per cell, indexed by local cell, so a slot recycle only changes its own cells and
    /// zooming needs no rebuild. Rows are repainted a few at a time every frame, which keeps it live without a hitch.
    /// </summary>
    [StaticConstructorOnStartup]
    public static class MinimapImage
    {
        internal const double FrameBudgetMs = 1.5;
        static readonly Color32 Rock = new(106, 105, 103, 255), Mountain = new(72, 71, 71, 255);
        static readonly Dictionary<TerrainDef, Color> terrainColors = new(), realTerrain = new();
        static readonly Dictionary<ThingDef, Color> plantColors = new();
        static readonly HashSet<Def> colourQueue = new();
        static readonly System.WeakReference<Map> lastMap = new(null);
        static Texture2D texture;
        static Color32[] pixels;
        static int nextRow, recycles, paintedRows;
        static float nextApply;
        static bool changed;
        internal static double BuildMilliseconds { get; private set; }
        internal static double StepMilliseconds { get; private set; }

        /// <summary>Repaints everything at the faster rate, after a colour setting changes.</summary>
        internal static void Invalidate() => paintedRows = 0;

        internal static Color TerrainColor(TerrainDef terrain)
        {
            if (terrainColors.TryGetValue(terrain, out var color)) return color;

            // Match the common surface textures at a glance without a GPU readback during a window change.
            color = terrain.defName switch
            {
                "Soil" => new Color32(109, 76, 48, 255),
                "SoilRich" => new Color32(91, 64, 41, 255),
                "Gravel" or "Riverbank" => new Color32(124, 111, 91, 255),
                "Sand" or "SoftSand" => new Color32(166, 138, 92, 255),
                "Mud" => new Color32(81, 63, 50, 255),
                "Marsh" or "MarshyTerrain" => new Color32(80, 84, 55, 255),
                "MossyTerrain" => new Color32(97, 102, 65, 255),
                "Ice" => new Color32(174, 192, 199, 255),
                "Concrete" or "PavedTile" => new Color32(126, 118, 107, 255),
                _ when terrain.IsWater => terrain.defName.IndexOf("Deep", StringComparison.OrdinalIgnoreCase) >= 0
                    ? new Color32(39, 73, 110, 255) : new Color32(65, 116, 147, 255),
                _ when terrain.defName.EndsWith("_Rough", StringComparison.Ordinal)
                    || terrain.defName.EndsWith("_RoughHewn", StringComparison.Ordinal)
                    || terrain.defName.EndsWith("_Smooth", StringComparison.Ordinal) => Rock,
                _ => Color.Lerp(terrain.fertility > .1f ? new Color32(109, 76, 48, 255)
                    : new Color32(126, 118, 107, 255), terrain.DrawColor, .28f)
            };
            terrainColors.Add(terrain, color);
            return color;
        }

        static Color Ground(TerrainDef terrain)
        {
            if (MinimapSettings.RealTerrain)
            {
                if (realTerrain.TryGetValue(terrain, out var real)) return real;
                colourQueue.Add(terrain);
                return TerrainColor(terrain);
            }
            if (!terrain.IsWater) return MinimapSettings.Colour(PaletteSlot.Ground);
            var water = MinimapSettings.Colour(PaletteSlot.Water);
            return terrain.defName.IndexOf("Deep", StringComparison.OrdinalIgnoreCase) >= 0 ? Color.Lerp(water, Color.black, .35f) : water;
        }

        static Color PlantColor(ThingDef def)
        {
            if (!MinimapSettings.RealPlants) return MinimapSettings.Colour(PaletteSlot.Plants);
            if (plantColors.TryGetValue(def, out var color)) return color;
            colourQueue.Add(def);
            return MinimapSettings.Colour(PaletteSlot.Plants);
        }

        /// <summary>Whether a terrain or plant already has a colour averaged from its texture.</summary>
        internal static bool HasRealColour(Def def) => def is TerrainDef t ? realTerrain.ContainsKey(t) : def is ThingDef p && plantColors.ContainsKey(p);

        /// <summary>Averages queued terrain and plant textures on the GPU, a few a frame, outside GUI drawing.</summary>
        internal static void Update()
        {
            if (colourQueue.Count == 0) return;
            int done = 0;
            foreach (var def in new List<Def>(colourQueue))
            {
                if (done++ >= 4) break;
                colourQueue.Remove(def);
                if (def is TerrainDef terrain)
                    realTerrain[terrain] = AverageColor(terrain.graphic?.MatSingle?.mainTexture, terrain.DrawColor) is { } t
                        ? Color.Lerp(t, TerrainColor(terrain), .25f) : TerrainColor(terrain);
                else if (def is ThingDef plant)
                    plantColors[plant] = AverageColor(plant.graphic?.MatSingle?.mainTexture, plant.graphicData?.color ?? Color.white)
                        ?? MinimapSettings.Colour(PaletteSlot.Plants);
            }
            if (colourQueue.Count == 0) Invalidate();
        }

        static Color? AverageColor(Texture source, Color tint)
        {
            if (source == null) return null;
            const int size = 8;
            var rt = RenderTexture.GetTemporary(size, size, 0, RenderTextureFormat.ARGB32);
            var previous = RenderTexture.active;
            try
            {
                Graphics.Blit(source, rt);
                RenderTexture.active = rt;
                var read = new Texture2D(size, size, TextureFormat.RGBA32, false);
                read.ReadPixels(new Rect(0, 0, size, size), 0, 0);
                read.Apply(false);
                float r = 0, g = 0, b = 0, a = 0;
                foreach (var p in read.GetPixels()) { r += p.r * p.a; g += p.g * p.a; b += p.b * p.a; a += p.a; }
                UnityEngine.Object.Destroy(read);
                if (a < .01f) return null;
                return new Color(r / a * tint.r, g / a * tint.g, b / a * tint.b);
            }
            catch (Exception e)
            {
                Log.WarningOnce($"[OpenWorld] Minimap could not average a texture colour: {e.Message}", 0x5a17);
                return null;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        static int LocalOrigin(int origin, int phase, int size) => GlobalGrid.Mod((origin - phase) * GlobalGrid.ChunkSize, size);
        internal static int OffsetX(Window w) => LocalOrigin(w.OriginX, w.PhaseX, w.Size);
        internal static int OffsetZ(Window w) => LocalOrigin(w.OriginZ, w.PhaseZ, w.Size);

        /// <summary>The image, with this frame's share of rows repainted.</summary>
        internal static Texture2D Texture(Window w)
        {
            if (Reset(w)) return Build(w);
            long start = Stopwatch.GetTimestamp();
            // After a recycle or a colour change, repaint faster so the new state shows within a few frames.
            if (recycles != w.Recycles) { recycles = w.Recycles; paintedRows = 0; }
            double budget = paintedRows < w.Size ? FrameBudgetMs * 2 : FrameBudgetMs;
            do
            {
                PaintRow(w, nextRow);
                nextRow = (nextRow + 1) % w.Size;
                paintedRows++;
                changed = true;
            }
            while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < budget);
            float now = Time.realtimeSinceStartup;
            if (changed && (now >= nextApply || paintedRows < w.Size)) { texture.SetPixels32(pixels); texture.Apply(false); changed = false; nextApply = now + .2f; }
            StepMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return texture;
        }

        static bool Reset(Window w)
        {
            if (texture != null && texture.width == w.Size && lastMap.TryGetTarget(out var map) && map == w.map) return false;
            if (texture == null || texture.width != w.Size)
            {
                if (texture != null) UnityEngine.Object.Destroy(texture);
                texture = new Texture2D(w.Size, w.Size, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
                pixels = new Color32[w.Size * w.Size];
            }
            lastMap.SetTarget(w.map);
            return true;
        }

        /// <summary>Paints every row now. Used when the minimap first shows a map, and by the self-test.</summary>
        internal static Texture2D Build(Window w)
        {
            Reset(w);
            long start = Stopwatch.GetTimestamp();
            for (int z = 0; z < w.Size; z++) PaintRow(w, z);
            texture.SetPixels32(pixels); texture.Apply(false);
            nextRow = 0; paintedRows = w.Size; recycles = w.Recycles; changed = false;
            BuildMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return texture;
        }

        /// <summary>A fixed per-cell value in [-0.5, 0.5], for the speckle that makes terrain read as texture.</summary>
        static float Grain(int x, int z)
        {
            uint h = (uint)(x * 374761393 + z * 668265263);
            h = (h ^ (h >> 13)) * 1274126177;
            return ((h ^ (h >> 16)) & 255) / 255f - .5f;
        }

        static Color32 Shade(Color c, float grain, float amount)
        {
            float k = 1 + grain * amount;
            return new Color(Mathf.Clamp01(c.r * k), Mathf.Clamp01(c.g * k), Mathf.Clamp01(c.b * k));
        }

        /// <summary>Walls and doors in the building colour; furniture you can see from above a shade darker.</summary>
        static bool BuildingColor(Building b, Color wallColor, bool real, out Color color)
        {
            var def = b.def;
            bool wall = def.IsWall || def.IsDoor || def.Fillage == FillCategory.Full;
            bool furniture = def.passability != Traversability.Standable || def.IsBed || def.building.isSittable || def.surfaceType != SurfaceType.None;
            color = default;
            if (!wall && !furniture) return false;
            var tone = real ? Color.Lerp(b.DrawColor, Color.white, wall ? .2f : 0f) : wallColor;
            color = wall ? tone : Color.Lerp(tone, Color.black, .25f);
            return true;
        }

        static void PaintRow(Window w, int z)
        {
            var map = w.map;
            var terrain = map.terrainGrid; var fog = map.fogGrid; var roof = map.roofGrid; var things = map.thingGrid;
            var indices = map.cellIndices;
            Color fogColor = MinimapSettings.Colour(PaletteSlot.Fog), wallColor = MinimapSettings.Colour(PaletteSlot.Buildings);
            bool plants = MinimapSettings.DrawPlants, realBuildings = MinimapSettings.RealBuildings, grain = MinimapSettings.RealTerrain;
            int row = z * w.Size;
            for (int x = 0; x < w.Size; x++)
            {
                int index = indices.CellToIndex(x, z);
                float noise = Grain(x, z);
                var t = terrain.TerrainAt(index);
                if (fog.IsFogged(index) || t.defName == "OpenWorld_Void") { pixels[row + x] = Shade(fogColor, noise, .25f); continue; }
                var list = things.ThingsListAtFast(index);
                Color color = default; bool found = false;
                for (int i = 0; i < list.Count && !found; i++)
                {
                    if (list[i] is not Building b || b.def.building == null) continue;
                    if (b.def.building.isNaturalRock)
                    {
                        color = Shade(grain ? Color.Lerp(b.DrawColor, Rock, .5f) : (Color)Rock, noise, grain ? .1f : 0);
                        found = true;
                    }
                    else found = BuildingColor(b, wallColor, realBuildings, out color);
                }
                if (!found && roof.RoofAt(index)?.isThickRoof == true) { color = Mountain; found = true; }
                if (!found)
                {
                    color = Ground(t);
                    if (plants)
                        for (int i = 0; i < list.Count; i++)
                            if (list[i] is Plant plant)
                            {
                                // Trees read as dark specks, like canopy seen from above; grass only tints the ground.
                                var leaf = PlantColor(plant.def);
                                color = plant.def.plant.IsTree ? Color.Lerp(color, leaf * .6f, .85f) : Color.Lerp(color, leaf, .1f + .2f * plant.Growth);
                                break;
                            }
                    if (grain) color = Shade(color, noise, .16f);
                }
                pixels[row + x] = color;
            }
        }
    }
}
