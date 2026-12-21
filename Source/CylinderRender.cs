using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Waylith.Rendering;
using NMatrix = System.Numerics.Matrix4x4;

namespace OpenWorld
{
    /// <summary>
    /// Renders across interior ring-buffer map seams while stopping at the window's logical border,
    /// and tracks global camera coordinates so panning past the border enters the AoE2 fog of war
    /// instead of wrapping around to the opposite side of the window.
    /// </summary>
    public static class CylinderRender
    {
        struct PassRect
        {
            public int Ox, Oz;
            public CellRect LocalClip;
        }

        const float UndiscoveredMarginCells = 200f;
        static float drawOffsetX, drawOffsetZ;
        static readonly AccessTools.FieldRef<CellRect> lastViewRect = AccessTools.StaticFieldRefAccess<CellRect>(AccessTools.Field(typeof(CameraDriver), "lastViewRect"));
        static readonly AccessTools.FieldRef<CameraDriver, Vector3> camRootPos = AccessTools.FieldRefAccess<CameraDriver, Vector3>("rootPos");
        static readonly AccessTools.FieldRef<CameraDriver, CameraPanner> camPanner = AccessTools.FieldRefAccess<CameraDriver, CameraPanner>("panner");

        static bool inGhost;
        public static bool CapturingChunk;
        public static int GhostDraws;
        public static int GhostPasses;

        // Global camera state for the currently viewed Window.
        static Map camMap;
        static double camGlobalX, camGlobalZ;
        static int activeBaseX, activeBaseZ;
        static float expectedLocalX, expectedLocalZ;
        static int cachedPassFrame = -1;
        static Map cachedPassMap;
        static readonly List<PassRect> framePasses = new List<PassRect>();
        static bool hasZeroPass;
        static CellRect zeroPassClip;

        static ChunkStore boundsStore;
        static int boundsVersion = -1, boundsCenterX;
        static double snapMinX, snapMaxX, snapMinZ, snapMaxZ;

        /// <summary>A closed window must not stay referenced by the camera caches.</summary>
        public static void ForgetMap(Map map) { if (camMap == map || cachedPassMap == map) ResetCameraState(); }

        public static void ResetCameraState()
        {
            camMap = null;
            cachedPassFrame = -1;
            cachedPassMap = null;
            framePasses.Clear();
            boundsStore = null;
            boundsVersion = -1;
        }

        internal static Window ActiveWindow(Map map) => map != null && !map.Disposed && Windows.TryGetInitialized(map, out var w) ? w : null;
        static bool TorusOnly(Map map) => Cylinder.On(map) && ActiveWindow(map) == null;
        internal static bool WantedTorus(Map map) => TorusOnly(map) && map == Find.CurrentMap && !inGhost && !CapturingChunk;

        static (int baseX, int baseZ) ComputeBase(Window w, double gx, double gz)
        {
            if (w.Fixed) return (w.OriginX * 50, w.OriginZ * 50);
            int minX = w.OriginX * 50, maxX = (w.OriginX + w.Slots) * 50;
            int minZ = w.OriginZ * 50, maxZ = (w.OriginZ + w.Slots) * 50;
            double cx = Math.Clamp(gx, minX, maxX - 0.0001);
            double cz = Math.Clamp(gz, minZ, maxZ - 0.0001);
            return (GlobalGrid.FloorDiv((int)Math.Floor(cx), w.Size) * w.Size,
                    GlobalGrid.FloorDiv((int)Math.Floor(cz), w.Size) * w.Size);
        }

        internal static void SyncFromCameraRoot(Window w) => SyncFromLocal(w, camRootPos(Find.CameraDriver));

        static void SyncFromLocal(Window w, Vector3 localPos)
        {
            camMap = w.map;
            int lx = GlobalGrid.Mod(Mathf.FloorToInt(localPos.x), w.Size);
            int lz = GlobalGrid.Mod(Mathf.FloorToInt(localPos.z), w.Size);
            var g = w.GlobalCell(new IntVec3(lx, 0, lz));
            float fx = localPos.x - Mathf.Floor(localPos.x);
            float fz = localPos.z - Mathf.Floor(localPos.z);
            // Adding in float can round 549.999 to the next slot at large global coordinates.
            camGlobalX = (double)g.x + fx;
            camGlobalZ = (double)g.z + fz;
            (activeBaseX, activeBaseZ) = ComputeBase(w, camGlobalX, camGlobalZ);
            expectedLocalX = (float)(camGlobalX - activeBaseX);
            expectedLocalZ = (float)(camGlobalZ - activeBaseZ);
        }

        public static void SnapCameraToPawn(Pawn pawn, ref Vector3 rootPos)
        {
            var w = ActiveWindow(pawn?.Map);
            if (w == null)
            {
                var pos = pawn.DrawPos;
                rootPos.x = ClampCameraX(pos.x, 0, 0);
                rootPos.z = ClampCameraZ(pos.z, 0, 0);
                return;
            }
            var cell = pawn.Position;
            var g = w.GlobalCell(cell);
            var delta = pawn.DrawPos - cell.ToVector3Shifted();
            camMap = w.map;
            camGlobalX = g.x + 0.5 + delta.x;
            camGlobalZ = g.z + 0.5 + delta.z;
            (activeBaseX, activeBaseZ) = ComputeBase(w, camGlobalX, camGlobalZ);
            rootPos.x = expectedLocalX = (float)(camGlobalX - activeBaseX);
            rootPos.z = expectedLocalZ = (float)(camGlobalZ - activeBaseZ);
        }

        public static void JumpCameraGlobal(Window w, double gx, double gz)
        {
            if (w == null) return;
            camMap = w.map;
            camGlobalX = gx;
            camGlobalZ = gz;
            (activeBaseX, activeBaseZ) = ComputeBase(w, camGlobalX, camGlobalZ);
            var driver = Find.CameraDriver;
            if (driver != null)
            {
                ref var rp = ref camRootPos(driver);
                rp.x = expectedLocalX = (float)(camGlobalX - activeBaseX);
                rp.z = expectedLocalZ = (float)(camGlobalZ - activeBaseZ);
                AccessTools.Method(typeof(CameraDriver), "ApplyPositionToGameObject").Invoke(driver, null);
            }
        }

        public static void GetGlobalViewCenter(Window w, out float gx, out float gz)
        {
            if (camMap != w.map) SyncFromLocal(w, Find.Camera.transform.position);
            gx = (float)camGlobalX;
            gz = (float)camGlobalZ;
        }

        public static void GetActiveBase(Window w, out int baseX, out int baseZ)
        {
            if (camMap != w.map) SyncFromLocal(w, Find.Camera.transform.position);
            baseX = activeBaseX;
            baseZ = activeBaseZ;
        }

        internal static CellRect GetGlobalViewRect(Window w)
        {
            GetActiveBase(w, out int baseX, out int baseZ);
            var view = Find.CameraDriver.CurrentViewRect;
            return new CellRect(view.minX + baseX, view.minZ + baseZ, view.Width, view.Height).ExpandedBy(2);
        }

        internal static bool TryGetSlotOffset(Window w, IntVec3 localCell, out int ox, out int oz)
        {
            if (w == null || !localCell.InBounds(w.map)) { ox = oz = 0; return false; }
            int slot = (localCell.z / 50) * w.Slots + (localCell.x / 50);
            if (slot < 0 || slot >= w.ChunkX.Count) { ox = oz = 0; return false; }
            if ((w.Owned.Count > 0 && !w.Owned[slot]) || w.Pending.Contains(slot)) { ox = oz = 0; return false; }
            GetActiveBase(w, out int baseX, out int baseZ);
            ox = (w.ChunkX[slot] * 50 - baseX) - (slot % w.Slots) * 50;
            oz = (w.ChunkZ[slot] * 50 - baseZ) - (slot / w.Slots) * 50;
            return true;
        }

        internal static void ForEachTorusShift(Action<int, int> draw)
        {
            var view = Find.CameraDriver.CurrentViewRect;
            int w = Cylinder.Width, h = Cylinder.Height;
            int x = view.maxX >= w - 1 ? w : view.minX <= 0 ? -w : 0;
            int z = view.maxZ >= h - 1 ? h : view.minZ <= 0 ? -h : 0;
            if (x != 0) draw(x, 0);
            if (z != 0) draw(0, z);
            if (x != 0 && z != 0) draw(x, z);
        }

        static void ComputeCameraBounds(Window w, out double minX, out double maxX, out double minZ, out double maxZ)
        {
            int winMinX = w.OriginX * 50, winMaxX = (w.OriginX + w.Slots) * 50;
            int winMinZ = w.OriginZ * 50, winMaxZ = (w.OriginZ + w.Slots) * 50;
            minX = winMinX; maxX = winMaxX;
            minZ = winMinZ; maxZ = winMaxZ;

            var grid = GlobalGrid.Current;
            if (grid != null)
            {
                int circ = grid.CircumferenceChunks;
                int centerX = w.Center.x;
                var store = ChunkStore.Current;
                if (store != null)
                {
                    if (boundsStore != store || boundsVersion != store.SnapshotVersion || boundsCenterX != centerX)
                    {
                        double sMinX = double.PositiveInfinity, sMaxX = double.NegativeInfinity;
                        double sMinZ = double.PositiveInfinity, sMaxZ = double.NegativeInfinity;
                        var snapshots = store.Snapshots;
                        for (int i = 0; i < snapshots.Count; i++)
                        {
                            var s = snapshots[i];
                            int ux = centerX + GlobalGrid.Mod(s.X - centerX + circ / 2, circ) - circ / 2;
                            sMinX = Math.Min(sMinX, ux * 50.0);
                            sMaxX = Math.Max(sMaxX, (ux + 1) * 50.0);
                            sMinZ = Math.Min(sMinZ, s.Z * 50.0);
                            sMaxZ = Math.Max(sMaxZ, (s.Z + 1) * 50.0);
                        }
                        boundsStore = store;
                        boundsVersion = store.SnapshotVersion;
                        boundsCenterX = centerX;
                        snapMinX = sMinX; snapMaxX = sMaxX; snapMinZ = sMinZ; snapMaxZ = sMaxZ;
                    }
                    minX = Math.Min(minX, snapMinX);
                    maxX = Math.Max(maxX, snapMaxX);
                    minZ = Math.Min(minZ, snapMinZ);
                    maxZ = Math.Max(maxZ, snapMaxZ);
                }
                foreach (var other in Windows.All)
                {
                    if (other == w) continue;
                    for (int i = 0; i < other.ChunkX.Count; i++)
                    {
                        if (other.Owned.Count > 0 && !other.Owned[i]) continue;
                        int ux = centerX + GlobalGrid.Mod(other.ChunkX[i] - centerX + circ / 2, circ) - circ / 2;
                        minX = Math.Min(minX, ux * 50.0);
                        maxX = Math.Max(maxX, (ux + 1) * 50.0);
                        minZ = Math.Min(minZ, other.ChunkZ[i] * 50.0);
                        maxZ = Math.Max(maxZ, (other.ChunkZ[i] + 1) * 50.0);
                    }
                }
                double poleMinZ = grid.SouthPoleRow * 50.0 - UndiscoveredMarginCells;
                double poleMaxZ = (grid.NorthPoleRow + 1) * 50.0 + UndiscoveredMarginCells;
                minZ = Math.Max(poleMinZ, minZ - UndiscoveredMarginCells);
                maxZ = Math.Min(poleMaxZ, maxZ + UndiscoveredMarginCells);
                if (maxX - minX >= grid.CircumferenceCells - 100)
                {
                    minX = double.NegativeInfinity;
                    maxX = double.PositiveInfinity;
                    return;
                }
            }
            else
            {
                minZ -= UndiscoveredMarginCells;
                maxZ += UndiscoveredMarginCells;
            }
            minX -= UndiscoveredMarginCells;
            maxX += UndiscoveredMarginCells;
        }

        static void EnsureFramePasses(Window w)
        {
            int frame = Time.frameCount;
            if (cachedPassFrame == frame && cachedPassMap == w.map) return;
            cachedPassFrame = frame;
            cachedPassMap = w.map;
            framePasses.Clear();
            hasZeroPass = false;
            zeroPassClip = CellRect.Empty;

            if (camMap != w.map) SyncFromLocal(w, Find.Camera.transform.position);
            var view = Find.CameraDriver.CurrentViewRect;
            var globalView = new CellRect(view.minX + activeBaseX, view.minZ + activeBaseZ, view.Width, view.Height).ExpandedBy(2);

            for (int i = 0; i < w.ChunkX.Count; i++)
            {
                if ((w.Owned.Count > 0 && !w.Owned[i]) || w.Pending.Contains(i)) continue;
                int cx = w.ChunkX[i], cz = w.ChunkZ[i];
                var g = new CellRect(cx * 50, cz * 50, 50, 50);
                if (!g.Overlaps(globalView)) continue;
                var l = new CellRect((i % w.Slots) * 50, (i / w.Slots) * 50, 50, 50);
                int ox = (g.minX - activeBaseX) - l.minX;
                int oz = (g.minZ - activeBaseZ) - l.minZ;
                int idx = -1;
                for (int p = 0; p < framePasses.Count; p++)
                    if (framePasses[p].Ox == ox && framePasses[p].Oz == oz) { idx = p; break; }
                if (idx < 0)
                    framePasses.Add(new PassRect { Ox = ox, Oz = oz, LocalClip = l });
                else
                {
                    var pr = framePasses[idx];
                    pr.LocalClip = pr.LocalClip.Encapsulate(l);
                    framePasses[idx] = pr;
                }
            }
            for (int p = 0; p < framePasses.Count; p++)
            {
                if (framePasses[p].Ox == 0 && framePasses[p].Oz == 0)
                {
                    hasZeroPass = true;
                    zeroPassClip = framePasses[p].LocalClip;
                    break;
                }
            }
        }

        // ---- Legacy torus ghost drawing (SelfTest.Mode == "seam", where Window == null)

        static void GhostTorus(Action draw)
        {
            var view = Find.CameraDriver.CurrentViewRect;
            int w = Cylinder.Width, h = Cylinder.Height;
            int x = view.maxX >= w - 1 ? w : view.minX <= 0 ? -w : 0;
            int z = view.maxZ >= h - 1 ? h : view.minZ <= 0 ? -h : 0;
            if (x != 0) Pass(x, 0, null, draw);
            if (z != 0) Pass(0, z, null, draw);
            if (x != 0 && z != 0) Pass(x, z, null, draw);
        }

        static void Pass(int offsetX, int offsetZ, CellRect? localClip, Action draw)
        {
            var cam = Find.CameraDriver;
            var real = cam.CurrentViewRect;
            var shifted = real;
            shifted.minX -= offsetX;
            shifted.maxX -= offsetX;
            shifted.minZ -= offsetZ;
            shifted.maxZ -= offsetZ;
            if (localClip.HasValue)
            {
                if (!shifted.Overlaps(localClip.Value)) return;
                shifted.ClipInsideRect(localClip.Value);
            }
            inGhost = true;
            drawOffsetX = offsetX;
            drawOffsetZ = offsetZ;
            lastViewRect() = shifted;
            try { draw(); }
            finally
            {
                lastViewRect() = real;
                inGhost = false;
                drawOffsetX = drawOffsetZ = 0;
            }
        }

        static void DrawNonZeroWindowPasses(Action draw)
        {
            for (int p = 0; p < framePasses.Count; p++)
            {
                var pr = framePasses[p];
                if (pr.Ox == 0 && pr.Oz == 0) continue;
                Pass(pr.Ox, pr.Oz, pr.LocalClip, draw);
            }
        }

        static NMatrix Shift(NMatrix m)
        {
            m.M14 += drawOffsetX * m.M44;
            m.M34 += drawOffsetZ * m.M44;
            return m;
        }

        [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.DrawMapMesh))]
        static class Patch_GhostSections
        {
            static readonly AccessTools.FieldRef<MapDrawer, Map> map = AccessTools.FieldRefAccess<MapDrawer, Map>("map");
            static bool Prefix(MapDrawer __instance, out (bool clipped, CellRect real) __state)
            {
                __state = default;
                var m = map(__instance);
                if (inGhost || CapturingChunk || m != Find.CurrentMap) return true;
                var w = ActiveWindow(m);
                if (w == null) return true;
                EnsureFramePasses(w);
                if (!hasZeroPass)
                {
                    DrawNonZeroWindowPasses(__instance.DrawMapMesh);
                    BorderFogDrawer.Draw(w);
                    return false;
                }
                var real = Find.CameraDriver.CurrentViewRect;
                var clipped = real;
                clipped.ClipInsideRect(zeroPassClip);
                if (clipped.IsEmpty)
                {
                    DrawNonZeroWindowPasses(__instance.DrawMapMesh);
                    BorderFogDrawer.Draw(w);
                    return false;
                }
                __state = (true, real);
                lastViewRect() = clipped;
                return true;
            }
            static void Postfix(MapDrawer __instance, (bool clipped, CellRect real) __state)
            {
                var m = map(__instance);
                if (__state.clipped) lastViewRect() = __state.real;
                if (inGhost || CapturingChunk || m != Find.CurrentMap) return;
                var w = ActiveWindow(m);
                if (w != null)
                {
                    if (framePasses.Count > (hasZeroPass ? 1 : 0))
                    {
                        GhostPasses += framePasses.Count - (hasZeroPass ? 1 : 0);
                        DrawNonZeroWindowPasses(__instance.DrawMapMesh);
                    }
                    BorderFogDrawer.Draw(w);
                    return;
                }
                if (WantedTorus(m))
                {
                    var view = Find.CameraDriver.CurrentViewRect;
                    int axes = (view.maxX >= Cylinder.Width - 1 || view.minX <= 0 ? 1 : 0)
                        + (view.maxZ >= Cylinder.Height - 1 || view.minZ <= 0 ? 1 : 0);
                    GhostPasses += axes == 2 ? 3 : axes;
                    GhostTorus(__instance.DrawMapMesh);
                }
            }
        }

        [HarmonyPatch(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings))]
        static class Patch_GhostThings
        {
            static readonly AccessTools.FieldRef<DynamicDrawManager, Map> map = AccessTools.FieldRefAccess<DynamicDrawManager, Map>("map");
            static bool Prefix(DynamicDrawManager __instance, out (bool clipped, CellRect real) __state)
            {
                __state = default;
                var m = map(__instance);
                if (inGhost || CapturingChunk || m != Find.CurrentMap) return true;
                var w = ActiveWindow(m);
                if (w == null) return true;
                EnsureFramePasses(w);
                if (!hasZeroPass)
                {
                    DrawNonZeroWindowPasses(__instance.DrawDynamicThings);
                    return false;
                }
                var real = Find.CameraDriver.CurrentViewRect;
                var clipped = real;
                clipped.ClipInsideRect(zeroPassClip);
                if (clipped.IsEmpty)
                {
                    DrawNonZeroWindowPasses(__instance.DrawDynamicThings);
                    return false;
                }
                __state = (true, real);
                lastViewRect() = clipped;
                return true;
            }
            static void Postfix(DynamicDrawManager __instance, (bool clipped, CellRect real) __state)
            {
                var m = map(__instance);
                if (__state.clipped) lastViewRect() = __state.real;
                if (inGhost || CapturingChunk || m != Find.CurrentMap) return;
                var w = ActiveWindow(m);
                if (w != null)
                {
                    DrawNonZeroWindowPasses(__instance.DrawDynamicThings);
                    return;
                }
                if (WantedTorus(m)) GhostTorus(__instance.DrawDynamicThings);
            }
        }

        [HarmonyPatch(typeof(DesignationManager), nameof(DesignationManager.DrawDesignations))]
        static class Patch_ClipDesignations
        {
            static bool Prefix(Map ___map, out (bool clipped, CellRect real) __state)
            {
                __state = default;
                if (inGhost || CapturingChunk || ___map != Find.CurrentMap) return true;
                var w = ActiveWindow(___map);
                if (w == null) return true;
                EnsureFramePasses(w);
                if (!hasZeroPass) return false;
                var real = Find.CameraDriver.CurrentViewRect;
                var clipped = real;
                clipped.ClipInsideRect(zeroPassClip);
                if (clipped.IsEmpty) return false;
                __state = (true, real);
                lastViewRect() = clipped;
                return true;
            }
            static void Postfix((bool clipped, CellRect real) __state)
            {
                if (__state.clipped) lastViewRect() = __state.real;
            }
        }

        [HarmonyPatch(typeof(OverlayDrawer), nameof(OverlayDrawer.DrawAllOverlays))]
        static class Patch_ClipOverlays
        {
            static bool Prefix(OverlayDrawer __instance)
            {
                var m = Find.CurrentMap;
                if (inGhost || CapturingChunk || m == null || m.overlayDrawer != __instance) return true;
                var w = ActiveWindow(m);
                if (w == null) return true;
                EnsureFramePasses(w);
                return hasZeroPass;
            }
        }

        [HarmonyPatch(typeof(MeshDrawSubmission), nameof(MeshDrawSubmission.Enqueue), new[] { typeof(MeshDrawCommand) }, new[] { ArgumentType.Ref })]
        static class Patch_EnqueueShift
        {
            static void Prefix(ref MeshDrawCommand command)
            {
                if ((drawOffsetX == 0 && drawOffsetZ == 0) || command.Instancing != null) return;
                GhostDraws++;
                var c = command;
                command = new MeshDrawCommand(c.Mesh, c.Material, c.PropertyRange, Shift(c.Matrix), c.SubmeshIndex, c.PassId, c.Instancing, c.RenderQueueOverride, c.Layer, c.Storage);
            }
        }

        [HarmonyPatch(typeof(MeshDrawSubmission), nameof(MeshDrawSubmission.EnqueueInstanced))]
        static class Patch_EnqueueInstancedShift
        {
            static void Prefix(ref ReadOnlySpan<NMatrix> matrices)
            {
                if (drawOffsetX == 0 && drawOffsetZ == 0) return;
                GhostDraws++;
                var moved = new NMatrix[matrices.Length];
                for (int i = 0; i < moved.Length; i++) moved[i] = Shift(matrices[i]);
                matrices = moved;
            }
        }

        /// <summary>
        /// On a Window map, sync global camera coordinates before Update runs (so recycles don't jump the view),
        /// clamp inside discovered bounds + opaque grey margin, and re-project into local coordinates after.
        /// On a Window-less torus (seam test), wrap both axes as before.
        /// </summary>
        [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
        static class Patch_CameraWrap
        {
            static void Prefix(CameraDriver __instance, ref Vector3 ___rootPos)
            {
                var w = ActiveWindow(Find.CurrentMap);
                if (w == null) { camMap = null; return; }
                if (camMap != w.map) { SyncFromLocal(w, ___rootPos); return; }
                var (newBaseX, newBaseZ) = ComputeBase(w, camGlobalX, camGlobalZ);
                if (newBaseX != activeBaseX || newBaseZ != activeBaseZ)
                {
                    activeBaseX = newBaseX; activeBaseZ = newBaseZ;
                    ___rootPos.x = expectedLocalX = (float)(camGlobalX - activeBaseX);
                    ___rootPos.z = expectedLocalZ = (float)(camGlobalZ - activeBaseZ);
                }
            }

            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var clamp = AccessTools.Method(typeof(UnityEngine.Mathf), nameof(UnityEngine.Mathf.Clamp), new[] { typeof(float), typeof(float), typeof(float) });
                var fieldX = AccessTools.Field(typeof(UnityEngine.Vector3), nameof(UnityEngine.Vector3.x));
                var fieldZ = AccessTools.Field(typeof(UnityEngine.Vector3), nameof(UnityEngine.Vector3.z));
                var list = new List<CodeInstruction>(code);
                int n = 0;
                for (int i = 0; i < list.Count - 1; i++)
                    if (list[i].Calls(clamp) && (list[i + 1].StoresField(fieldX) || list[i + 1].StoresField(fieldZ)))
                    {
                        list[i].operand = AccessTools.Method(typeof(CylinderRender), list[i + 1].StoresField(fieldX) ? nameof(ClampCameraX) : nameof(ClampCameraZ));
                        n++;
                    }
                if (n != 2) Log.Error($"[OpenWorld] CameraDriver.Update transpiler expected 2 axis clamps, replaced {n}");
                return list;
            }
        }

        [HarmonyPatch(typeof(CameraDriver), "ApplyPositionToGameObject")]
        static class Patch_ApplyCameraPos
        {
            static void Prefix(CameraDriver __instance, ref Vector3 ___rootPos)
            {
                var w = ActiveWindow(Find.CurrentMap);
                if (w == null) return;
                if (camMap != w.map) SyncFromLocal(w, ___rootPos);
                else if (camPanner(__instance).Moving)
                {
                    // PanToMapLoc targets local coordinates; keep global camera aligned with it.
                    SyncFromLocal(w, ___rootPos);
                }
                else
                {
                    camGlobalX += ___rootPos.x - expectedLocalX;
                    camGlobalZ += ___rootPos.z - expectedLocalZ;
                }
                // Wrap planetary east-west only if we walked completely around the circumference.
                var grid = GlobalGrid.Current;
                if (grid != null && !w.Fixed)
                {
                    double centerX = w.Center.x * 50.0 + 25.0;
                    double circ = grid.CircumferenceCells;
                    if (camGlobalX - centerX > circ * 0.5) camGlobalX -= circ;
                    else if (centerX - camGlobalX > circ * 0.5) camGlobalX += circ;
                }
                (activeBaseX, activeBaseZ) = ComputeBase(w, camGlobalX, camGlobalZ);
                ___rootPos.x = expectedLocalX = (float)(camGlobalX - activeBaseX);
                ___rootPos.z = expectedLocalZ = (float)(camGlobalZ - activeBaseZ);
            }
        }

        [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.JumpToCurrentMapLoc), typeof(Vector3))]
        static class Patch_JumpToLoc
        {
            static void Postfix(Vector3 ___rootPos)
            {
                var w = ActiveWindow(Find.CurrentMap);
                if (w != null) SyncFromLocal(w, ___rootPos);
            }
        }

        [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.SetRootPosAndSize))]
        static class Patch_SetRootPosAndSize
        {
            static void Postfix(Vector3 ___rootPos)
            {
                var w = ActiveWindow(Find.CurrentMap);
                if (w != null) SyncFromLocal(w, ___rootPos);
            }
        }

        public static float ClampCameraX(float x, float min, float max)
        {
            var w = ActiveWindow(Find.CurrentMap);
            if (w != null)
            {
                if (camMap != w.map) SyncFromLocal(w, new Vector3(x, 0, 0));
                ComputeCameraBounds(w, out double minX, out double maxX, out _, out _);
                if (double.IsInfinity(minX)) return x;
                return Mathf.Clamp(x, (float)(minX - activeBaseX), (float)(maxX - activeBaseX));
            }
            return ClampCamera(x, min, max, Cylinder.Width);
        }

        public static float ClampCameraZ(float z, float min, float max)
        {
            var w = ActiveWindow(Find.CurrentMap);
            if (w != null)
            {
                if (camMap != w.map) SyncFromLocal(w, new Vector3(0, 0, z));
                ComputeCameraBounds(w, out _, out _, out double minZ, out double maxZ);
                return Mathf.Clamp(z, (float)(minZ - activeBaseZ), (float)(maxZ - activeBaseZ));
            }
            return ClampCamera(z, min, max, Cylinder.Height);
        }

        static float ClampCamera(float value, float min, float max, int size)
        {
            if (!Cylinder.On(Find.CurrentMap)) return UnityEngine.Mathf.Clamp(value, min, max);
            return ((value % size) + size) % size; // float modulo differs from int GlobalGrid.Mod
        }

        /// <summary>No vanilla edge clippers on any OpenWorld window or torus: AoE2 fog of war handles the border.</summary>
        [HarmonyPatch(typeof(MapEdgeClipDrawer), nameof(MapEdgeClipDrawer.DrawClippers))]
        static class Patch_DrawClippers
        {
            static bool Prefix(Map map) => !Cylinder.On(map) && ActiveWindow(map) == null;
        }

        /// <summary>Resolve a raw camera-space map position to global/chunk/local coordinates on the active window or torus.</summary>
        public static bool TryResolveMouse(Vector3 rawPos, out Window w, out IntVec3 globalCell, out IntVec3 chunk, out bool owned, out Vector3 localPos)
        {
            var map = Find.CurrentMap;
            w = ActiveWindow(map);
            if (w != null)
            {
                if (camMap != w.map) SyncFromLocal(w, Find.Camera.transform.position);
                int fxFloor = Mathf.FloorToInt(rawPos.x);
                int fzFloor = Mathf.FloorToInt(rawPos.z);
                int gx = fxFloor + activeBaseX;
                int gz = fzFloor + activeBaseZ;
                globalCell = new IntVec3(gx, 0, gz);
                chunk = new IntVec3(GlobalGrid.FloorDiv(gx, 50), 0, GlobalGrid.FloorDiv(gz, 50));
                owned = w.Owns(chunk.x, chunk.z) && !w.Pending.Contains(w.SlotIndex(chunk.x, chunk.z));
                if (owned)
                {
                    var cell = w.LocalCell(globalCell);
                    float fx = Mathf.Clamp(rawPos.x - fxFloor, 0f, 0.999f);
                    float fz = Mathf.Clamp(rawPos.z - fzFloor, 0f, 0.999f);
                    localPos = new Vector3(cell.x + fx, rawPos.y, cell.z + fz);
                }
                else
                {
                    localPos = new Vector3(-1f, rawPos.y, -1f);
                }
                return true;
            }
            if (Cylinder.On(map))
            {
                globalCell = IntVec3.Invalid;
                chunk = IntVec3.Invalid;
                owned = true;
                float lx = Mathf.Clamp(((rawPos.x % Cylinder.Width) + Cylinder.Width) % Cylinder.Width, 0f, Cylinder.Width - 0.001f);
                float lz = Mathf.Clamp(((rawPos.z % Cylinder.Height) + Cylinder.Height) % Cylinder.Height, 0f, Cylinder.Height - 0.001f);
                localPos = new Vector3(lx, rawPos.y, lz);
                return true;
            }
            globalCell = IntVec3.Invalid;
            chunk = IntVec3.Invalid;
            owned = false;
            localPos = rawPos;
            return false;
        }

        public static Vector3 LocalMouseMapPosition()
        {
            var raw = UI.MouseMapPosition();
            return TryResolveMouse(raw, out _, out _, out _, out _, out var localPos) ? localPos : raw;
        }

        /// <summary>Clicking on the drawn copy past an interior seam hits the real cell; clicking on AoE2 fog returns Invalid.</summary>
        [HarmonyPatch(typeof(UI), nameof(UI.MouseCell))]
        static class Patch_MouseCell
        {
            static void Postfix(ref IntVec3 __result)
            {
                if (!TryResolveMouse(UI.MouseMapPosition(), out var w, out var globalCell, out _, out bool owned, out var localPos))
                    return;
                if (w != null)
                {
                    __result = owned ? w.LocalCell(globalCell) : IntVec3.Invalid;
                    return;
                }
                __result = IntVec3.FromVector3(localPos);
            }
        }
    }
}
