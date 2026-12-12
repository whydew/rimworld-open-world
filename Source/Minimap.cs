using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    [StaticConstructorOnStartup]
    static class Minimap
    {
        const int Sample = 5, PanelSize = 200;
        static readonly int controlHint = "OpenWorldMinimap".GetHashCode();
        static readonly Color32 Fog = new(19, 21, 23, 255), Rock = new(106, 105, 103, 255),
            Mountain = new(72, 71, 71, 255), Wall = new(224, 213, 186, 255),
            Furniture = new(169, 144, 109, 255);
        static readonly Color Vegetation = new Color32(68, 78, 36, 255);
        static readonly Color MarkerOutline = new(.09f, .08f, .07f);
        static readonly Color Shadow = new(0, 0, 0, .35f);
        static readonly TipSignal Tooltip = new("Minimap: click to move camera");
        static readonly Dictionary<TerrainDef, Color> terrainColors = new();
        static readonly System.WeakReference<Map> lastMap = new(null), pawnMap = new(null);
        static readonly List<(IntVec3 Cell, Color Color, float Size)> pawns = new();
        static Texture2D dot;
        static Texture2D texture;
        static Color32[] pixels;
        static int originX, originZ, recycles;
        static float nextImage, nextPawns;
        internal static bool Enabled = true;
        internal static double BuildMilliseconds { get; private set; }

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

        internal static Texture2D Refresh(Window w, bool force = false)
        {
            float now = Time.realtimeSinceStartup;
            if (!force && lastMap.TryGetTarget(out var map) && map == w.map && originX == w.OriginX
                && originZ == w.OriginZ && recycles == w.Recycles && now < nextImage) return texture;
            long start = Stopwatch.GetTimestamp();
            int size = w.Size / Sample;
            if (texture == null || texture.width != size)
            {
                if (texture != null) UnityEngine.Object.Destroy(texture);
                texture = new Texture2D(size, size, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
                pixels = new Color32[size * size];
            }
            int offsetX = LocalOrigin(w.OriginX, w.PhaseX, w.Size), offsetZ = LocalOrigin(w.OriginZ, w.PhaseZ, w.Size);
            var terrain = w.map.terrainGrid; var fog = w.map.fogGrid; var roof = w.map.roofGrid;
            var edifices = w.map.edificeGrid; var indices = w.map.cellIndices;
            var things = w.map.thingGrid;
            for (int z = 0; z < size; z++)
            {
                int localZ = (offsetZ + z * Sample + Sample / 2) % w.Size;
                for (int x = 0; x < size; x++)
                {
                    var c = new IntVec3((offsetX + x * Sample + Sample / 2) % w.Size, 0, localZ);
                    int index = indices.CellToIndex(c);
                    Color32 color = Fog;
                    if (!fog.IsFogged(index))
                    {
                        var t = terrain.TerrainAt(index);
                        var edifice = edifices[c];
                        if (t.defName == "OpenWorld_Void") color = Fog;
                        else if (roof.RoofAt(c)?.isThickRoof == true) color = Mountain;
                        else if (edifice?.def.building?.isNaturalRock == true) color = Rock;
                        else
                        {
                            var ground = TerrainColor(t);
                            foreach (var thing in things.ThingsListAtFast(index))
                            {
                                if (thing is not Plant plant) continue;
                                ground = Color.Lerp(ground, Vegetation, plant.def.plant.IsTree ? .28f : .12f);
                                break;
                            }
                            color = ground;
                        }
                    }
                    pixels[z * size + x] = color;
                }
            }
            // Stamp occupied cells so a narrow wall or small piece of furniture survives terrain sampling.
            foreach (var building in w.map.listerBuildings.allBuildingsColonist)
            {
                bool wall = building.def.IsWall;
                foreach (var c in building.OccupiedRect())
                {
                    if (fog.IsFogged(c)) continue;
                    int x = GlobalGrid.Mod(c.x - offsetX, w.Size) / Sample;
                    int z = GlobalGrid.Mod(c.z - offsetZ, w.Size) / Sample;
                    int pixel = z * size + x;
                    if (wall || !pixels[pixel].Equals(Wall)) pixels[pixel] = wall ? Wall : Furniture;
                }
            }
            texture.SetPixels32(pixels); texture.Apply(false);
            lastMap.SetTarget(w.map); originX = w.OriginX; originZ = w.OriginZ; recycles = w.Recycles;
            nextImage = now + 3f; BuildMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return texture;
        }

        static int LocalOrigin(int origin, int phase, int size) => GlobalGrid.Mod((origin - phase) * GlobalGrid.ChunkSize, size);
        internal static IntVec3 Offset(Window w, IntVec3 local) => new IntVec3(
            GlobalGrid.Mod(local.x - LocalOrigin(w.OriginX, w.PhaseX, w.Size), w.Size), 0,
            GlobalGrid.Mod(local.z - LocalOrigin(w.OriginZ, w.PhaseZ, w.Size), w.Size));
        internal static IntVec3 Local(Window w, int x, int z) => w.LocalCell(new IntVec3(w.OriginX * GlobalGrid.ChunkSize + x, 0, w.OriginZ * GlobalGrid.ChunkSize + z));

        static Texture2D CreateDot()
        {
            const int size = 16;
            var result = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float distance = new Vector2(x + .5f - size / 2f, y + .5f - size / 2f).magnitude;
                    result.SetPixel(x, y, new Color(1, 1, 1, Mathf.Clamp01(size / 2f - distance)));
                }
            result.Apply(false, true);
            return result;
        }

        static void Draw(Window w, Rect panel, Rect image)
        {
            var mapImage = Refresh(w);
            Widgets.DrawBoxSolid(new Rect(panel.x + 2, panel.y + 3, panel.width + 1, panel.height + 1), Shadow);
            Widgets.DrawWindowBackground(panel);
            GUI.DrawTexture(image, mapImage);
            float now = Time.realtimeSinceStartup;
            if (!pawnMap.TryGetTarget(out var map) || map != w.map || now >= nextPawns)
            {
                pawnMap.SetTarget(w.map); nextPawns = now + .5f; pawns.Clear();
                var spawned = w.map.mapPawns.AllPawnsSpawned;
                for (int i = 0; i < spawned.Count; i++)
                {
                    var p = spawned[i];
                    if (p.IsColonist) pawns.Add((p.Position, new Color(.70f, 1f, .52f), 6f));
                    else if (!p.Position.Fogged(w.map))
                    {
                        if (p.HostileTo(Faction.OfPlayer)) pawns.Add((p.Position, new Color(1f, .32f, .28f), 6f));
                        else if (p.RaceProps.Animal && p.Faction == Faction.OfPlayer)
                            pawns.Add((p.Position, new Color(.85f, .83f, .73f), 3f));
                    }
                }
            }
            float scale = image.width / w.Size;
            var color = GUI.color;
            var view = Find.CameraDriver.CurrentViewRect;
            CylinderRender.GetGlobalViewCenter(w, out float gx, out float gz);
            float centerX = gx - w.OriginX * GlobalGrid.ChunkSize;
            float centerZ = gz - w.OriginZ * GlobalGrid.ChunkSize;
            float minX = image.x + (centerX - view.Width * .5f) * scale;
            float minY = image.yMax - (centerZ + view.Height * .5f) * scale;
            float maxX = minX + view.Width * scale, maxY = minY + view.Height * scale;
            GUI.color = new Color(.94f, .89f, .73f);
            Widgets.DrawBox(Rect.MinMaxRect(Mathf.Max(image.xMin, minX), Mathf.Max(image.yMin, minY),
                Mathf.Min(image.xMax, maxX), Mathf.Min(image.yMax, maxY)));
            if (dot == null) dot = CreateDot();
            foreach (var pawn in pawns)
            {
                var c = Offset(w, pawn.Cell);
                float x = image.x + (c.x + .5f) * scale, y = image.yMax - (c.z + .5f) * scale;
                float radius = pawn.Size / 2f;
                GUI.color = MarkerOutline;
                GUI.DrawTexture(new Rect(x - radius - 1, y - radius - 1, pawn.Size + 2, pawn.Size + 2), dot);
                GUI.color = pawn.Color;
                GUI.DrawTexture(new Rect(x - radius, y - radius, pawn.Size, pawn.Size), dot);
            }
            GUI.color = color;
        }

        public static void OnGUI(Window w)
        {
            if (!Enabled || !w.Initialized || w.Building || !WorldRendererUtility.DrawingMap || Find.UIRoot.screenshotMode.FiltersCurrentEvent) return;
            var panel = new Rect(UI.screenWidth - PanelSize - 12, 132, PanelSize, PanelSize);
            var image = panel.ContractedBy(5);
            var e = Event.current;
            int id = GUIUtility.GetControlID(controlHint, FocusType.Passive, panel);
            if (e.type == EventType.Repaint)
            {
                Draw(w, panel, image);
                TooltipHandler.TipRegion(panel, Tooltip);
            }
            if (e.type == EventType.MouseDown && e.button == 0 && panel.Contains(e.mousePosition) && !Mouse.IsInputBlockedNow)
                GUIUtility.hotControl = id;
            if (GUIUtility.hotControl != id) return;
            if ((e.type == EventType.MouseDown && e.button == 0) || e.type == EventType.MouseDrag)
            {
                int x = Mathf.Clamp((int)((e.mousePosition.x - image.x) * w.Size / image.width), 0, w.Size - 1);
                int z = Mathf.Clamp((int)((image.yMax - e.mousePosition.y) * w.Size / image.height), 0, w.Size - 1);
                FollowCam.Enabled = false;
                Find.CameraDriver.JumpToCurrentMapLoc(Local(w, x, z));
                e.Use();
            }
            if (e.type == EventType.MouseUp && e.button == 0) { GUIUtility.hotControl = 0; e.Use(); }
        }

        [HarmonyPatch(typeof(PlaySettings), nameof(PlaySettings.DoPlaySettingsGlobalControls))]
        static class ToggleButton
        {
            static void Postfix(WidgetRow row, bool worldView)
            {
                if (!worldView && Windows.IsWindow(Find.CurrentMap))
                    row.ToggleableIcon(ref Enabled, TexButton.ShowWorldFeatures, "Show window minimap");
            }
        }
    }
}
