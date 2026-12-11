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
        static readonly Color Fog = new Color(.11f, .12f, .13f), Water = new Color(.20f, .40f, .54f),
            Rock = new Color(.40f, .42f, .43f), Roof = new Color(.27f, .26f, .25f),
            Ground = new Color(.36f, .43f, .30f), Paved = new Color(.60f, .56f, .46f);
        static readonly System.WeakReference<Map> lastMap = new(null), pawnMap = new(null);
        static readonly List<(IntVec3 Cell, bool Hostile)> pawns = new();
        static Texture2D texture;
        static Color32[] pixels;
        static int originX, originZ, recycles;
        static float nextImage, nextPawns;
        internal static bool Enabled = true;
        internal static double BuildMilliseconds { get; private set; }

        internal static Texture2D Refresh(Window w)
        {
            float now = Time.realtimeSinceStartup;
            if (lastMap.TryGetTarget(out var map) && map == w.map && originX == w.OriginX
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
            for (int z = 0; z < size; z++)
            {
                int localZ = (offsetZ + z * Sample + Sample / 2) % w.Size;
                for (int x = 0; x < size; x++)
                {
                    var c = new IntVec3((offsetX + x * Sample + Sample / 2) % w.Size, 0, localZ);
                    int index = indices.CellToIndex(c);
                    Color color = Fog;
                    if (!fog.IsFogged(c))
                    {
                        var t = terrain.TerrainAt(index);
                        var edifice = edifices[c];
                        if (t.defName == "OpenWorld_Void") color = Fog;
                        else if (t.IsWater) color = Water;
                        else if (edifice?.def.building?.isNaturalRock == true) color = Rock;
                        else if (roof.RoofAt(c) != null) color = Roof;
                        else color = Color.Lerp(t.fertility > .1f ? Ground : Paved, t.DrawColor, .08f);
                    }
                    pixels[z * size + x] = color;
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

        static void Draw(Window w, Rect panel, Rect image)
        {
            var mapImage = Refresh(w);
            Widgets.DrawWindowBackground(panel);
            GUI.DrawTexture(image, mapImage);
            float now = Time.realtimeSinceStartup;
            if (!pawnMap.TryGetTarget(out var map) || map != w.map || now >= nextPawns)
            {
                pawnMap.SetTarget(w.map); nextPawns = now + .5f; pawns.Clear();
                foreach (var p in w.map.mapPawns.AllPawnsSpawned)
                {
                    if (p.IsColonist) pawns.Add((p.Position, false));
                    else if (!p.Position.Fogged(w.map) && p.HostileTo(Faction.OfPlayer)) pawns.Add((p.Position, true));
                }
            }
            float scale = image.width / w.Size;
            var color = GUI.color;
            foreach (var pawn in pawns)
            {
                var c = Offset(w, pawn.Cell);
                float x = image.x + (c.x + .5f) * scale, y = image.yMax - (c.z + .5f) * scale;
                GUI.color = new Color(.11f, .13f, .10f);
                GUI.DrawTexture(new Rect(x - 4, y - 4, 8, 8), TexUI.DotHighlight);
                GUI.color = pawn.Hostile ? new Color(1f, .37f, .31f) : new Color(.65f, 1f, .47f);
                GUI.DrawTexture(new Rect(x - 2.5f, y - 2.5f, 5, 5), TexUI.DotHighlight);
            }
            var view = Find.CameraDriver.CurrentViewRect;
            var center = Offset(w, view.CenterCell);
            float minX = image.x + (center.x - view.Width * .5f) * scale;
            float minY = image.yMax - (center.z + view.Height * .5f) * scale;
            float maxX = minX + view.Width * scale, maxY = minY + view.Height * scale;
            GUI.color = new Color(.94f, .89f, .73f);
            Widgets.DrawBox(Rect.MinMaxRect(Mathf.Max(image.xMin, minX), Mathf.Max(image.yMin, minY),
                Mathf.Min(image.xMax, maxX), Mathf.Min(image.yMax, maxY)));
            GUI.color = color;
        }

        public static void OnGUI(Window w)
        {
            if (!Enabled || !w.Initialized || w.Building || !WorldRendererUtility.DrawingMap || Find.UIRoot.screenshotMode.FiltersCurrentEvent) return;
            var panel = new Rect(UI.screenWidth - PanelSize - 12, 132, PanelSize, PanelSize);
            var image = panel.ContractedBy(5);
            var e = Event.current;
            int id = GUIUtility.GetControlID(controlHint, FocusType.Passive, panel);
            if (e.type == EventType.Repaint) Draw(w, panel, image);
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
