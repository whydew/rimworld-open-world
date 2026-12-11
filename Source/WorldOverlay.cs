using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    [StaticConstructorOnStartup]
    public sealed class WorldOverlay : WorldDrawLayer
    {
        public int ExploredTiles, WindowCount, DiscoveredCount;
        string state;
        // Vanilla tile layers (pollution, debug noise) tint with vertex colours on this material.
        static Material material;
        static Material Material => material ??= new Material(WorldMaterials.VertexColorTransparent);
        public override bool VisibleInBackground => false;
        public override bool VisibleWhenLayerNotSelected => false;
        public static WorldOverlay Current => Find.WorldGrid.Surface.GetLayer<WorldOverlay>();
        public static void Invalidate() => Current?.SetDirty();
        public static void Refresh()
        {
            var layer = Current; if (layer == null) return;
            string next = string.Join(";", Windows.All.Where(w => !w.Building).Select(w => $"{w.map.uniqueID}:{w.OriginX}:{w.OriginZ}:{w.Recycles}" + string.Join(",", w.Group.Select(p => Windows.Chunk(w, p))))) + ";" + ChunkStore.Current.Snapshots.Count + ";" + Destinations.Current.Entries.Count(d => d.Discovered);
            if (next != layer.state) { layer.state = next; layer.SetDirty(); }
        }
        public override IEnumerable Regenerate()
        {
            foreach (var item in base.Regenerate()) yield return item;
            if (Verse.Current.Game == null || Windows.All.Count == 0) yield break;
            var grid = GlobalGrid.Current; var windows = Windows.All.Where(w => !w.Building).ToList(); Destinations.Current.Ensure();
            var loaded = windows.SelectMany(w => Windows.Addresses(w).Where(c => w.Owns(c.x, c.z))).ToList();
            var explored = loaded.Concat(ChunkStore.Current.Snapshots.Select(s => new IntVec3(s.X, 0, s.Z))).Select(c => grid.TileAtChunk(c.x, c.z)).ToHashSet();
            var ranges = windows.SelectMany(Windows.Addresses).Select(c => grid.TileAtChunk(c.x, c.z)).ToHashSet();
            ExploredTiles = explored.Count; WindowCount = windows.Count; DiscoveredCount = Destinations.Current.Entries.Count(d => d.Discovered);
            Color exploredColor = new Color(0.15f, 0.65f, 0.75f, 0.3f), windowColor = new Color(0.25f, 0.95f, 0.4f, 0.4f), groupColor = new Color(1f, 0.85f, 0.15f, 1f), destinationColor = new Color(1f, 0.6f, 0.1f, 1f);
            foreach (int tile in explored) Tile(tile, exploredColor, 0.04f);
            foreach (int tile in ranges) Tile(tile, windowColor, 0.06f);
            foreach (var w in windows)
                foreach (var c in w.Group.Take(1).Select(p => Windows.Chunk(w, p))) Marker(grid.TileAtChunk(c.x, c.z), groupColor, false);
            foreach (var d in Destinations.Current.Entries.Where(d => d.Discovered)) Marker(d.Tile, destinationColor, true);
            FinalizeMesh(MeshParts.All);
        }
        void Tile(int tile, Color color, float altitude)
        {
            var vertices = new List<Vector3>(); Find.WorldGrid.GetTileVertices(tile, vertices); var mesh = GetSubMesh(Material); int start = mesh.verts.Count;
            for (int i = 0; i < vertices.Count; i++)
            {
                mesh.verts.Add(vertices[i] + vertices[i].normalized * altitude); mesh.uvs.Add(Vector2.zero); mesh.colors.Add(color);
                if (i < vertices.Count - 2) { mesh.tris.Add(start + i + 2); mesh.tris.Add(start + i + 1); mesh.tris.Add(start); }
            }
        }
        void Marker(int tile, Color color, bool ring)
        {
            var vertices = new List<Vector3>(); Find.WorldGrid.GetTileVertices(tile, vertices);
            var center = Find.WorldGrid.GetTileCenter(tile); var mesh = GetSubMesh(Material);
            for (int i = 0; i < vertices.Count; i++)
            {
                int start = mesh.verts.Count; var a = vertices[i]; var b = vertices[(i + 1) % vertices.Count];
                foreach (var v in new[] { Vector3.Lerp(center, a, ring ? .85f : .22f), Vector3.Lerp(center, b, ring ? .85f : .22f), Vector3.Lerp(center, b, ring ? .7f : 0), Vector3.Lerp(center, a, ring ? .7f : 0) })
                { mesh.verts.Add(v.normalized * (center.magnitude + .09f)); mesh.uvs.Add(Vector2.zero); mesh.colors.Add(color); }
                mesh.tris.AddRange(new[] { start + 2, start + 1, start, start + 3, start + 2, start });
            }
        }
    }
    [HarmonyPatch(typeof(PlanetLayer), nameof(PlanetLayer.InitializeLayer))]
    static class Patch_OpenWorldDrawLayer
    {
        static void Postfix(PlanetLayer __instance)
        {
            if (!__instance.IsRootSurface || __instance.GetLayer<WorldOverlay>() != null) return;
            var layer = new WorldOverlay(); layer.Initialize(__instance); __instance.WorldDrawLayers.Add(layer);
        }
    }
}
