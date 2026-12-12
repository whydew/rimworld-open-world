using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Profile;

namespace OpenWorld
{
    /// <summary>
    /// Keeps map overlay toggles, room/zone field edges, beauty/inspector overlays, and thing GUI overlays
    /// continuous across all active chunks of a Window, including across ring-buffer wrap seams.
    /// </summary>
    public static class OverlayRender
    {
        public static int LastCellBoolSlotsDrawn;
        public static int LastCellBoolNonZeroSlotsDrawn;

        sealed class SlotBoolCache
        {
            public Map Map;
            public int Slots;
            public Mesh[] Meshes;
            public bool[] HasMesh;
            public int[] BuiltStamp;
            public int[] BuiltChunkX;
            public int[] BuiltChunkZ;
            public int DirtyStamp = 1;
            public bool CareAboutVertexColors;

            public void Reset(Map map, int slots)
            {
                DestroyMeshes();
                Map = map;
                Slots = slots;
                int total = slots * slots;
                Meshes = new Mesh[total];
                HasMesh = new bool[total];
                BuiltStamp = new int[total];
                BuiltChunkX = new int[total];
                BuiltChunkZ = new int[total];
                for (int i = 0; i < total; i++) BuiltStamp[i] = -1;
                CareAboutVertexColors = false;
            }

            public void DestroyMeshes()
            {
                if (Meshes == null) return;
                for (int i = 0; i < Meshes.Length; i++)
                {
                    if (Meshes[i] != null)
                    {
                        UnityEngine.Object.Destroy(Meshes[i]);
                        Meshes[i] = null;
                    }
                    HasMesh[i] = false;
                }
            }
        }

        static readonly ConditionalWeakTable<CellBoolDrawer, SlotBoolCache> cellBoolCaches = new ConditionalWeakTable<CellBoolDrawer, SlotBoolCache>();
        static readonly Dictionary<Map, List<System.WeakReference<SlotBoolCache>>> cachesByMap = new Dictionary<Map, List<System.WeakReference<SlotBoolCache>>>();

        static void RegisterCache(Map map, SlotBoolCache cache)
        {
            if (map == null) return;
            if (!cachesByMap.TryGetValue(map, out var list))
            {
                list = new List<System.WeakReference<SlotBoolCache>>();
                cachesByMap[map] = list;
            }
            list.Add(new System.WeakReference<SlotBoolCache>(cache));
        }

        static void ReleaseMapCaches(Map map)
        {
            if (map == null || !cachesByMap.TryGetValue(map, out var list)) return;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].TryGetTarget(out var cache)) cache.DestroyMeshes();
            }
            cachesByMap.Remove(map);
        }

        static void ClearAllCaches()
        {
            foreach (var list in cachesByMap.Values)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].TryGetTarget(out var cache)) cache.DestroyMeshes();
                }
            }
            cachesByMap.Clear();
        }

        [HarmonyPatch(typeof(Game), nameof(Game.DeinitAndRemoveMap))]
        static class Patch_ReleaseMapOverlayCaches
        {
            static void Postfix(Map map) => ReleaseMapCaches(map);
        }

        [HarmonyPatch(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld))]
        static class Patch_ClearAllOverlayCaches
        {
            static void Postfix() => ClearAllCaches();
        }

        [HarmonyPatch(typeof(CellBoolDrawer))]
        static class Patch_CellBoolDrawer
        {
            static readonly AccessTools.FieldRef<CellBoolDrawer, Material> material =
                AccessTools.FieldRefAccess<CellBoolDrawer, Material>("material");
            static readonly AccessTools.FieldRef<CellBoolDrawer, List<Mesh>> meshes =
                AccessTools.FieldRefAccess<CellBoolDrawer, List<Mesh>>("meshes");
            static readonly AccessTools.FieldRef<CellBoolDrawer, int> mapSizeX =
                AccessTools.FieldRefAccess<CellBoolDrawer, int>("mapSizeX");
            static readonly AccessTools.FieldRef<CellBoolDrawer, int> mapSizeZ =
                AccessTools.FieldRefAccess<CellBoolDrawer, int>("mapSizeZ");
            static readonly AccessTools.FieldRef<CellBoolDrawer, Func<int, Color>> extraColorGetter =
                AccessTools.FieldRefAccess<CellBoolDrawer, Func<int, Color>>("extraColorGetter");
            static readonly AccessTools.FieldRef<CellBoolDrawer, Func<int, bool>> cellBoolGetter =
                AccessTools.FieldRefAccess<CellBoolDrawer, Func<int, bool>>("cellBoolGetter");
            static readonly Action<CellBoolDrawer, bool> createMaterial =
                AccessTools.MethodDelegate<Action<CellBoolDrawer, bool>>(AccessTools.Method(typeof(CellBoolDrawer), "CreateMaterialIfNeeded"));

            static readonly List<Vector3> verts = new List<Vector3>();
            static readonly List<int> tris = new List<int>();
            static readonly List<Color> colors = new List<Color>();
            static readonly List<int> visibleSlots = new List<int>();

            [HarmonyPatch(nameof(CellBoolDrawer.SetDirty))]
            [HarmonyPostfix]
            static void SetDirtyPostfix(CellBoolDrawer __instance)
            {
                if (cellBoolCaches.TryGetValue(__instance, out var cache)) cache.DirtyStamp++;
            }

            [HarmonyPatch(nameof(CellBoolDrawer.Notify_ColorChanged))]
            [HarmonyPostfix]
            static void NotifyColorChangedPostfix(CellBoolDrawer __instance)
            {
                if (cellBoolCaches.TryGetValue(__instance, out var cache))
                {
                    cache.DirtyStamp++;
                    cache.CareAboutVertexColors = false;
                }
            }

            [HarmonyPatch("ActuallyDraw")]
            [HarmonyPrefix]
            static bool ActuallyDrawPrefix(CellBoolDrawer __instance)
            {
                var map = Find.CurrentMap;
                var w = CylinderRender.ActiveWindow(map);
                if (w == null || mapSizeX(__instance) != w.Size || mapSizeZ(__instance) != w.Size) return true;

                if (!cellBoolCaches.TryGetValue(__instance, out var cache))
                {
                    cache = new SlotBoolCache();
                    cellBoolCaches.Add(__instance, cache);
                }
                if (cache.Map != w.map || cache.Slots != w.Slots)
                {
                    cache.Reset(w.map, w.Slots);
                    RegisterCache(w.map, cache);
                }

                var globalView = CylinderRender.GetGlobalViewRect(w);
                CylinderRender.GetActiveBase(w, out int baseX, out int baseZ);

                visibleSlots.Clear();
                for (int i = 0; i < w.ChunkX.Count; i++)
                {
                    if ((w.Owned.Count > 0 && !w.Owned[i]) || w.Pending.Contains(i)) continue;
                    var g = new CellRect(w.ChunkX[i] * 50, w.ChunkZ[i] * 50, 50, 50);
                    if (g.Overlaps(globalView)) visibleSlots.Add(i);
                }

                var boolGetter = cellBoolGetter(__instance);
                var colorGetter = extraColorGetter(__instance);
                float y = AltitudeLayer.MapDataOverlay.AltitudeFor();
                int size = w.Size;

                for (int v = 0; v < visibleSlots.Count; v++)
                {
                    int i = visibleSlots[v];
                    int cx = w.ChunkX[i], cz = w.ChunkZ[i];
                    if (cache.BuiltStamp[i] == cache.DirtyStamp && cache.BuiltChunkX[i] == cx && cache.BuiltChunkZ[i] == cz)
                        continue;

                    int lx0 = (i % w.Slots) * 50;
                    int lz0 = (i / w.Slots) * 50;
                    verts.Clear();
                    tris.Clear();
                    colors.Clear();

                    for (int j = lx0; j < lx0 + 50; j++)
                    {
                        for (int k = lz0; k < lz0 + 50; k++)
                        {
                            int index = CellIndicesUtility.CellToIndex(j, k, size);
                            if (!boolGetter(index)) continue;

                            int baseVert = verts.Count;
                            verts.Add(new Vector3(j, y, k));
                            verts.Add(new Vector3(j, y, k + 1));
                            verts.Add(new Vector3(j + 1, y, k + 1));
                            verts.Add(new Vector3(j + 1, y, k));

                            Color extra = colorGetter(index);
                            if (extra != Color.white) cache.CareAboutVertexColors = true;
                            colors.Add(extra);
                            colors.Add(extra);
                            colors.Add(extra);
                            colors.Add(extra);

                            tris.Add(baseVert);
                            tris.Add(baseVert + 1);
                            tris.Add(baseVert + 2);
                            tris.Add(baseVert);
                            tris.Add(baseVert + 2);
                            tris.Add(baseVert + 3);
                        }
                    }

                    if (verts.Count > 0)
                    {
                        var mesh = cache.Meshes[i];
                        if (mesh == null)
                        {
                            mesh = new Mesh { name = "CellBoolDrawer_Slot" };
                            cache.Meshes[i] = mesh;
                        }
                        else
                        {
                            mesh.Clear();
                        }
                        mesh.SetVertices(verts);
                        mesh.SetTriangles(tris, 0);
                        mesh.SetColors(colors);
                        cache.HasMesh[i] = true;
                    }
                    else
                    {
                        if (cache.Meshes[i] != null) cache.Meshes[i].Clear();
                        cache.HasMesh[i] = false;
                    }

                    verts.Clear();
                    tris.Clear();
                    colors.Clear();
                    cache.BuiltStamp[i] = cache.DirtyStamp;
                    cache.BuiltChunkX[i] = cx;
                    cache.BuiltChunkZ[i] = cz;
                }

                createMaterial(__instance, cache.CareAboutVertexColors);
                var mat = material(__instance);
                if (mat != null)
                {
                    for (int v = 0; v < visibleSlots.Count; v++)
                    {
                        int i = visibleSlots[v];
                        if (!cache.HasMesh[i]) continue;
                        int ox = (w.ChunkX[i] * 50 - baseX) - (i % w.Slots) * 50;
                        int oz = (w.ChunkZ[i] * 50 - baseZ) - (i / w.Slots) * 50;
                        Graphics.DrawMesh(cache.Meshes[i], Matrix4x4.Translate(new Vector3(ox, 0f, oz)), mat, 0);
                        LastCellBoolSlotsDrawn++;
                        if (ox != 0 || oz != 0) LastCellBoolNonZeroSlotsDrawn++;
                    }
                }
                visibleSlots.Clear();
                return false;
            }

            [HarmonyPatch("ActuallyDraw")]
            [HarmonyPostfix]
            static void ActuallyDrawPostfix(CellBoolDrawer __instance)
            {
                var map = Find.CurrentMap;
                if (!CylinderRender.WantedTorus(map)) return;
                var mat = material(__instance);
                var list = meshes(__instance);
                if (mat == null || list == null || list.Count == 0) return;
                CylinderRender.ForEachTorusShift((dx, dz) =>
                {
                    var matrix = Matrix4x4.Translate(new Vector3(dx, 0f, dz));
                    for (int i = 0; i < list.Count; i++)
                        Graphics.DrawMesh(list[i], matrix, mat, 0);
                });
            }
        }

        static long CellKey(int x, int z) => ((long)x << 32) | (uint)z;

        static bool TryAddOwnedGlobal(Window w, IntVec3 c, HashSet<long> set, List<IntVec3> list)
        {
            if (!c.InBounds(w.map)) return false;
            int slot = (c.z / 50) * w.Slots + (c.x / 50);
            if (slot < 0 || slot >= w.ChunkX.Count) return false;
            if ((w.Owned.Count > 0 && !w.Owned[slot]) || w.Pending.Contains(slot)) return false;
            var g = w.GlobalCell(c);
            if (set.Add(CellKey(g.x, g.z)) && list != null) list.Add(g);
            return true;
        }

        [HarmonyPatch(typeof(GenDraw), nameof(GenDraw.DrawFieldEdges), new[] { typeof(List<IntVec3>), typeof(Color), typeof(float?), typeof(HashSet<IntVec3>), typeof(int) })]
        static class Patch_DrawFieldEdges
        {
            static readonly AccessTools.FieldRef<Material> targetSquareMatSide =
                AccessTools.StaticFieldRefAccess<Material>(AccessTools.Field(typeof(GenDraw), "TargetSquareMatSide"));
            static readonly AccessTools.FieldRef<int> mainTexId =
                AccessTools.StaticFieldRefAccess<int>(AccessTools.Field(typeof(GenDraw), "MainTex"));
            static readonly AccessTools.FieldRef<List<Matrix4x4>> instancingMatrices =
                AccessTools.StaticFieldRefAccess<List<Matrix4x4>>(AccessTools.Field(typeof(GenDraw), "instancingMatrices"));

            static readonly HashSet<long> globalCells = new HashSet<long>();
            static readonly HashSet<long> globalIgnore = new HashSet<long>();
            static readonly List<IntVec3> globalPoints = new List<IntVec3>();

            static bool Prefix(List<IntVec3> cells, Color color, float? altOffset, HashSet<IntVec3> ignoreBorderCells, int renderQueue)
            {
                var map = Find.CurrentMap;
                var w = CylinderRender.ActiveWindow(map);
                if (w == null || cells == null) return true;

                globalCells.Clear();
                globalIgnore.Clear();
                globalPoints.Clear();

                for (int i = 0; i < cells.Count; i++)
                    TryAddOwnedGlobal(w, cells[i], globalCells, globalPoints);

                if (globalPoints.Count == 0)
                {
                    globalCells.Clear();
                    return false;
                }

                if (ignoreBorderCells != null)
                {
                    foreach (var c in ignoreBorderCells)
                        TryAddOwnedGlobal(w, c, globalIgnore, null);
                }

                Material mat = MaterialPool.MatFrom((Texture2D)targetSquareMatSide().mainTexture, ShaderDatabase.Transparent, color, renderQueue);
                mat.GetTexture(mainTexId()).wrapMode = TextureWrapMode.Clamp;
                mat.enableInstancing = true;

                CylinderRender.GetActiveBase(w, out int baseX, out int baseZ);
                float y = altOffset ?? (Rand.ValueSeeded(color.ToOpaque().GetHashCode()) * 0.03658537f / 10f);
                float alt = AltitudeLayer.MetaOverlays.AltitudeFor() + y;
                var matrices = instancingMatrices();
                matrices.Clear();

                for (int i = 0; i < globalPoints.Count; i++)
                {
                    var g = globalPoints[i];
                    for (int k = 0; k < 4; k++)
                    {
                        var d = GenAdj.CardinalDirections[k];
                        long nk = CellKey(g.x + d.x, g.z + d.z);
                        if (!globalCells.Contains(nk) && !globalIgnore.Contains(nk))
                        {
                            matrices.Add(Matrix4x4.TRS(
                                new Vector3(g.x - baseX + 0.5f, alt, g.z - baseZ + 0.5f),
                                new Rot4(k).AsQuat,
                                Vector3.one));
                        }
                    }
                }

                if (matrices.Count > 0)
                    Graphics.DrawMeshInstanced(MeshPool.plane10, 0, mat, matrices);

                globalCells.Clear();
                globalIgnore.Clear();
                globalPoints.Clear();
                return false;
            }
        }

        [HarmonyPatch(typeof(GenDraw), nameof(GenDraw.DrawDiagonalStripes))]
        static class Patch_DrawDiagonalStripes
        {
            static readonly AccessTools.FieldRef<Material> diagonalStripesMat =
                AccessTools.StaticFieldRefAccess<Material>(AccessTools.Field(typeof(GenDraw), "DiagonalStripesMat"));
            static readonly AccessTools.FieldRef<int> mainTexId =
                AccessTools.StaticFieldRefAccess<int>(AccessTools.Field(typeof(GenDraw), "MainTex"));
            static readonly AccessTools.FieldRef<List<Matrix4x4>> instancingMatrices =
                AccessTools.StaticFieldRefAccess<List<Matrix4x4>>(AccessTools.Field(typeof(GenDraw), "instancingMatrices"));

            static readonly HashSet<long> globalCells = new HashSet<long>();
            static readonly List<IntVec3> globalPoints = new List<IntVec3>();

            static bool Prefix(List<IntVec3> cells, Color? color, float? altOffset, int renderQueue)
            {
                var map = Find.CurrentMap;
                var w = CylinderRender.ActiveWindow(map);
                if (w == null || cells == null) return true;

                globalCells.Clear();
                globalPoints.Clear();
                for (int i = 0; i < cells.Count; i++)
                    TryAddOwnedGlobal(w, cells[i], globalCells, globalPoints);

                if (globalPoints.Count == 0)
                {
                    globalCells.Clear();
                    return false;
                }

                Color c = color ?? Color.white;
                Material mat = MaterialPool.MatFrom((Texture2D)diagonalStripesMat().mainTexture, ShaderDatabase.Transparent, c, renderQueue);
                mat.GetTexture(mainTexId()).wrapMode = TextureWrapMode.Repeat;
                mat.enableInstancing = true;

                CylinderRender.GetActiveBase(w, out int baseX, out int baseZ);
                float y = altOffset ?? (Rand.ValueSeeded(c.ToOpaque().GetHashCode()) * 0.03658537f / 10f);
                float alt = AltitudeLayer.MetaOverlays.AltitudeFor() + y;
                var matrices = instancingMatrices();
                matrices.Clear();

                for (int i = 0; i < globalPoints.Count; i++)
                {
                    var g = globalPoints[i];
                    matrices.Add(Matrix4x4.TRS(
                        new Vector3(g.x - baseX + 0.5f, alt, g.z - baseZ + 0.5f),
                        Quaternion.identity,
                        Vector3.one));
                }

                if (matrices.Count > 0)
                    Graphics.DrawMeshInstanced(MeshPool.plane10, 0, mat, matrices);

                globalCells.Clear();
                globalPoints.Clear();
                return false;
            }
        }

        [HarmonyPatch(typeof(BeautyUtility), nameof(BeautyUtility.FillBeautyRelevantCells))]
        static class Patch_BeautyRelevantCells
        {
            static readonly AccessTools.FieldRef<HashSet<Room>> visibleRooms =
                AccessTools.StaticFieldRefAccess<HashSet<Room>>(AccessTools.Field(typeof(BeautyUtility), "visibleRooms"));

            static bool Prefix(IntVec3 root, Map map)
            {
                var w = CylinderRender.ActiveWindow(map);
                if (w == null) return true;

                BeautyUtility.beautyRelevantCells.Clear();
                if (!root.InBounds(map)) return false;
                int rootSlot = (root.z / 50) * w.Slots + (root.x / 50);
                if ((w.Owned.Count > 0 && !w.Owned[rootSlot]) || w.Pending.Contains(rootSlot)) return false;

                Room room = root.GetRoom(map);
                if (room == null) return false;

                var rooms = visibleRooms();
                rooms.Clear();
                rooms.Add(room);
                if (room.IsDoorway)
                {
                    foreach (Region neighbor in room.FirstRegion.Neighbors)
                        rooms.Add(neighbor.Room);
                }

                IntVec3 gRoot = w.GlobalCell(root);
                for (int i = 0; i < BeautyUtility.SampleNumCells_Beauty; i++)
                {
                    IntVec3 g = gRoot + GenRadial.RadialPattern[i];
                    int cx = GlobalGrid.FloorDiv(g.x, 50), cz = GlobalGrid.FloorDiv(g.z, 50);
                    if (!w.Owns(cx, cz) || w.Pending.Contains(w.SlotIndex(cx, cz))) continue;

                    IntVec3 c = w.LocalCell(g);
                    if (c.Fogged(map)) continue;

                    Room room2 = c.GetRoom(map);
                    if (!rooms.Contains(room2))
                    {
                        bool adjacentToVisible = false;
                        for (int j = 0; j < 8; j++)
                        {
                            IntVec3 ng = g + GenAdj.AdjacentCells[j];
                            int ncx = GlobalGrid.FloorDiv(ng.x, 50), ncz = GlobalGrid.FloorDiv(ng.z, 50);
                            if (w.Owns(ncx, ncz) && !w.Pending.Contains(w.SlotIndex(ncx, ncz)) && rooms.Contains(w.LocalCell(ng).GetRoom(map)))
                            {
                                adjacentToVisible = true;
                                break;
                            }
                        }
                        if (!adjacentToVisible) continue;
                    }
                    BeautyUtility.beautyRelevantCells.Add(c);
                }
                rooms.Clear();
                return false;
            }
        }

        [HarmonyPatch(typeof(GenMapUI), nameof(GenMapUI.LabelDrawPosFor), new[] { typeof(IntVec3) })]
        static class Patch_LabelDrawPosCell
        {
            static void Prefix(ref IntVec3 center)
            {
                var w = CylinderRender.ActiveWindow(Find.CurrentMap);
                if (w != null && CylinderRender.TryGetSlotOffset(w, center, out int ox, out int oz))
                    center = new IntVec3(center.x + ox, center.y, center.z + oz);
            }
        }

        [HarmonyPatch(typeof(GenMapUI), nameof(GenMapUI.LabelDrawPosFor), new[] { typeof(Thing), typeof(float) })]
        static class Patch_LabelDrawPosThing
        {
            static bool Prefix(Thing thing, float worldOffsetZ, ref Vector2 __result)
            {
                if (thing == null || !thing.Spawned) return true;
                var w = CylinderRender.ActiveWindow(thing.Map);
                if (w == null || thing.Map != Find.CurrentMap) return true;
                if (!CylinderRender.TryGetSlotOffset(w, thing.Position, out int ox, out int oz) || (ox == 0 && oz == 0))
                    return true;

                Vector3 drawPos = thing.DrawPos;
                drawPos.x += ox;
                drawPos.z += oz + worldOffsetZ;
                Vector2 result = Find.Camera.WorldToScreenPoint(drawPos) / Prefs.UIScale;
                result.y = (float)UI.screenHeight - result.y;
                if (thing is Pawn pawn)
                {
                    if (!pawn.RaceProps.Humanlike) result.y -= 4f;
                    else if (pawn.DevelopmentalStage.Baby()) result.y -= 8f;
                }
                __result = result;
                return false;
            }
        }

        [HarmonyPatch(typeof(GenUI), nameof(GenUI.RenderMouseoverBracket))]
        static class Patch_RenderMouseoverBracket
        {
            static readonly AccessTools.FieldRef<Material> mouseoverBracketMat =
                AccessTools.StaticFieldRefAccess<Material>(AccessTools.Field(typeof(GenUI), "MouseoverBracketMaterial"));

            static bool Prefix()
            {
                var w = CylinderRender.ActiveWindow(Find.CurrentMap);
                if (w == null) return true;
                IntVec3 c = UI.MouseCell();
                if (!CylinderRender.TryGetSlotOffset(w, c, out int ox, out int oz)) return false;
                Vector3 position = c.ToVector3ShiftedWithAltitude(AltitudeLayer.MetaOverlays) + new Vector3(ox, 0f, oz);
                Graphics.DrawMesh(MeshPool.plane10, position, Quaternion.identity, mouseoverBracketMat(), 0);
                return false;
            }
        }

        [HarmonyPatch(typeof(ThingOverlays), nameof(ThingOverlays.ThingOverlaysOnGUI))]
        static class Patch_ThingOverlaysOnGUI
        {
            static bool Prefix()
            {
                if (Event.current.type != EventType.repaint) return true;
                var map = Find.CurrentMap;
                var w = CylinderRender.ActiveWindow(map);
                if (w == null) return true;

                CellRect globalView = CylinderRender.GetGlobalViewRect(w);
                List<Thing> list = map.listerThings.ThingsInGroup(ThingRequestGroup.HasGUIOverlay);
                for (int i = 0; i < list.Count; i++)
                {
                    Thing thing = list[i];
                    IntVec3 pos = thing.Position;
                    if (!pos.InBounds(map) || map.fogGrid.IsFogged(pos)) continue;
                    int slot = (pos.z / 50) * w.Slots + (pos.x / 50);
                    if ((w.Owned.Count > 0 && !w.Owned[slot]) || w.Pending.Contains(slot)) continue;
                    if (!globalView.Contains(w.GlobalCell(pos))) continue;
                    try
                    {
                        thing.DrawGUIOverlay();
                    }
                    catch (Exception ex)
                    {
                        Log.Error("Exception drawing ThingOverlay for " + thing?.ToString() + ": " + ex);
                    }
                }
                return false;
            }
        }
    }
}
