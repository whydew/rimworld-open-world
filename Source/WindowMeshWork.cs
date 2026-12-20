using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    static class WindowMeshes
    {
        static readonly AccessTools.FieldRef<MapDrawer, Section[,]> sections = AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections");
        static readonly AccessTools.FieldRef<Section, bool> anyDirty = AccessTools.FieldRefAccess<Section, bool>("anyLayerDirty");
        static readonly AccessTools.FieldRef<Section, List<SectionLayer>> sectionLayers = AccessTools.FieldRefAccess<Section, List<SectionLayer>>("layers");
        static readonly AccessTools.FieldRef<Section, List<SectionLayer_Dynamic>> sectionDynamic = AccessTools.FieldRefAccess<Section, List<SectionLayer_Dynamic>>("dynamic");
        static readonly Queue<Mesh> pendingMeshes = new Queue<Mesh>();
        internal static int PendingMeshCount => pendingMeshes.Count;
        // During a strip's visual pass retain invalidations even if the camera
        // draws the changed section and clears its dirty flags before unload.
        internal static Dictionary<Section, bool> PreparedImages;
        static int budgetFrame = -1, regenerated, deferred, totalGen2;
        static double frameMs, netFrameMs, worstFrameMs, worstNetFrameMs, worstSectionMs, totalGcMs, totalGen2Ms;
        static void Frame()
        {
            if (budgetFrame == Time.frameCount) return;
            worstFrameMs = Math.Max(worstFrameMs, frameMs);
            worstNetFrameMs = Math.Max(worstNetFrameMs, netFrameMs);
            budgetFrame = Time.frameCount; frameMs = 0; netFrameMs = 0;
        }
        internal static bool Available() { Frame(); return Loading.Flushing || CylinderRender.CapturingChunk || frameMs < 6; }
        static bool Begin(Section section, out TimingSample state)
        {
            state = default;
            if (Loading.Flushing || Current.ProgramState != ProgramState.Playing || !Windows.IsWindow(section.map)) return true;
            if (!Available()) { deferred++; return false; }
            if (PreparedImages?.ContainsKey(section) == true) PreparedImages[section] = false;
            state = TimingSample.Start(trackCpu: false);
            return true;
        }
        static void End(TimingSample state)
        {
            if (state.Started == 0) return;
            state.Stop(out double ms, out double netMs, out double gcMs, out double gen2Ms, out int gen2);
            frameMs += ms; netFrameMs += netMs; regenerated++;
            worstSectionMs = Math.Max(worstSectionMs, ms);
            worstFrameMs = Math.Max(worstFrameMs, frameMs);
            worstNetFrameMs = Math.Max(worstNetFrameMs, netFrameMs);
            totalGcMs += gcMs;
            if (gen2 > 0) { totalGen2 += gen2; totalGen2Ms += gen2Ms; }
        }
        public static void ReportBudget()
        {
            Perf.TestLog.Trace($"[OWTEST] perf meshBudget sections={regenerated} deferred={deferred} worstFrameMs={worstFrameMs:F1} worstNetFrameMs={worstNetFrameMs:F1} worstSectionMs={worstSectionMs:F1} gen2={totalGen2} gen2PauseMs={totalGen2Ms:F1} gcPauseMs={totalGcMs:F1}");
            if (SelfTest.Enabled)
            {
                string detail = worstFrameMs > worstNetFrameMs + 0.1 || totalGcMs > 0.1 ? $" (wall {worstFrameMs:F1} ms, gen2 {totalGen2}, gen2Pause {totalGen2Ms:F1} ms, gc {totalGcMs:F1} ms)" : "";
                SelfTest.CheckTiming(worstNetFrameMs <= 351, $"loading: section regeneration worst frame {worstNetFrameMs:F1} ms <= 351 ms{detail}");
            }
            regenerated = deferred = totalGen2 = 0; worstFrameMs = worstNetFrameMs = worstSectionMs = totalGcMs = totalGen2Ms = 0;
        }
        // Both paths regenerate visible meshes: TryUpdate during MapUpdate, and dirty layers
        // during DrawSection (including wrap ghosts). Keep one budget across all maps and passes.
        [HarmonyPatch(typeof(Section), nameof(Section.TryUpdate))]
        static class Patch_UpdateBudget
        {
            static bool Prefix(Section __instance, CellRect view, out TimingSample __state, ref bool __result)
            {
                __state = default;
                if (__instance.dirtyFlags == 0 || !__instance.CellRect.Overlaps(view)) return true;
                if (Begin(__instance, out __state)) return true;
                __result = false; return false;
            }
            static void Postfix(TimingSample __state) => End(__state);
        }
        [HarmonyPatch(typeof(Section), "RegenerateDirtyLayers")]
        static class Patch_DrawBudget
        {
            static bool Prefix(Section __instance, out TimingSample __state) => Begin(__instance, out __state);
            static void Postfix(TimingSample __state) => End(__state);
        }
        internal static bool Dirty(Section section) => section.dirtyFlags != 0 || anyDirty(section);
        internal static IEnumerable<Section> InSlot(Map map, CellRect rect)
        {
            var grid = sections(map.mapDrawer);
            if (grid == null) yield break;
            for (int x = rect.minX / Section.Size; x <= rect.maxX / Section.Size; x++)
                for (int z = rect.minZ / Section.Size; z <= rect.maxZ / Section.Size; z++)
                    if (grid[x, z] is Section s) yield return s;
        }
        // Work on finished slots while the strip is still loading. Shared sections wait
        // for the next slot so we don't build them twice, first with a band of void.
        public static void WarmSlot(Map map, CellRect rect, CellRect next, HashSet<Section> completed)
        {
            if (Loading.Flushing || map != Find.CurrentMap) return;
            completed.UnionWith(InSlot(map, rect));
            // Revisit sections that missed the last frame's budget or were dirtied
            // again by a neighbouring fog reveal. Background takes any remainder.
            foreach (var section in completed)
            {
                if (!Available()) break;
                if (Dirty(section) && !section.CellRect.Overlaps(next)) Regenerate(section);
            }
        }
        static void Regenerate(Section section)
        {
            // In 1.7 an offscreen TryUpdate consumes the flags but retains each
            // affected layer's Dirty bit. A nonzero flag gets past the early return
            // so TryUpdate can consume those bits without rebuilding every layer.
            if (section.dirtyFlags == 0) section.dirtyFlags = (ulong)RimWorld.MapMeshFlagDefOf.FogOfWar;
            var sample = ExpeditionMetrics.StartSample();
            section.TryUpdate(section.CellRect);
            sample?.End("meshRegenerate");
        }
        // A 17-cell section can intersect at most two 50-cell slots on
        // each axis. Keep shared sections if even one corner is live.
        static bool TouchesOwnedSlot(Window w, CellRect rect)
        {
            if (w.Owned.Count == 0) return true;
            int first = rect.minX / GlobalGrid.ChunkSize, last = rect.maxX / GlobalGrid.ChunkSize;
            int south = rect.minZ / GlobalGrid.ChunkSize * w.Slots, north = rect.maxZ / GlobalGrid.ChunkSize * w.Slots;
            return w.Owned[south + first] || w.Owned[south + last] || w.Owned[north + first] || w.Owned[north + last];
        }
        static IEnumerable<Section> Ordered(Map map, IntVec3 center, Window compact = null)
        {
            var grid = sections(map.mapDrawer);
            if (grid == null) return Enumerable.Empty<Section>();
            int Delta(int a, int b, int size) { int d = Math.Abs(a - b); return Math.Min(d, size - d); }
            return grid.Cast<Section>().Where(s => s != null && Dirty(s) &&
                (compact == null || TouchesOwnedSlot(compact, s.CellRect))).OrderBy(s =>
                Math.Max(Delta(s.CellRect.CenterCell.x, center.x, map.Size.x), Delta(s.CellRect.CenterCell.z, center.z, map.Size.z)));
        }
        static readonly List<(int dist, Section section)> dirtyScratch = new List<(int dist, Section section)>();
        static void CollectDirty(Window w, IntVec3 center, int halfWidth, int halfHeight)
        {
            dirtyScratch.Clear();
            var grid = sections(w.map.mapDrawer);
            if (grid == null) return;
            int sx = w.map.Size.x, sz = w.map.Size.z;
            int rows = grid.GetLength(0), cols = grid.GetLength(1);
            for (int x = 0; x < rows; x++)
                for (int z = 0; z < cols; z++)
                {
                    var s = grid[x, z];
                    if (s == null || !Dirty(s) || !TouchesOwnedSlot(w, s.CellRect)) continue;
                    var c = s.CellRect.CenterCell;
                    int dx = Math.Abs(c.x - center.x), dz = Math.Abs(c.z - center.z);
                    dx = Math.Min(dx, sx - dx); dz = Math.Min(dz, sz - dz);
                    if (dx > halfWidth || dz > halfHeight) continue;
                    dirtyScratch.Add((Math.Max(dx, dz), s));
                }
            if (dirtyScratch.Count > 1) dirtyScratch.Sort((a, b) => a.dist.CompareTo(b.dist));
        }
        public static IEnumerable<bool> Warm(Map map, IntVec3 center)
        {
            // How much is left to draw depends on this peer's camera and frames, so in multiplayer a loading job doesn't wait for
            // it; the per-frame background pass draws the arrival instead.
            if (Mp.Active) yield break;
            var view = Find.CameraDriver.CurrentViewRect;
            int halfWidth = Math.Max(6 * Section.Size, view.Width / 2 + 2 * Section.Size);
            int halfHeight = Math.Max(5 * Section.Size, view.Height / 2 + 2 * Section.Size);
            var timer = Stopwatch.StartNew(); double total = 0, worst = 0; int count = 0;
            var warmed = new List<Section>();
            foreach (var section in Ordered(map, center).ToList())
            {
                var c = section.CellRect.CenterCell;
                int dx = Math.Abs(c.x - center.x), dz = Math.Abs(c.z - center.z);
                if (Math.Min(dx, map.Size.x - dx) > halfWidth || Math.Min(dz, map.Size.z - dz) > halfHeight) continue;
                while (Dirty(section))
                {
                    if (!Available()) { yield return false; continue; }
                    timer.Restart(); Regenerate(section);
                    double ms = timer.Elapsed.TotalMilliseconds; total += ms; worst = Math.Max(worst, ms); count++;
                    yield return true;
                }
                warmed.Add(section);
            }
            if (SelfTest.Enabled) SelfTest.Check(warmed.All(s => !Dirty(s)), "loading: warmed arrival sections have clean mesh flags");
            Perf.TestLog.Trace($"[OWTEST] perf meshWarm sections={count} ms={total:F1} worstStepMs={worst:F1}");
        }
        internal static void FinishStrip(Window w, Stopwatch timer, double budgetMs)
        {
            if (w.map != Find.CurrentMap) return;
            while (w.RecycledSections.Count > 0 && timer.Elapsed.TotalMilliseconds < budgetMs && Available())
            {
                var section = w.RecycledSections.Dequeue();
                if (Dirty(section)) Regenerate(section);
            }
        }
        /// <summary>Regenerates dirty sections for up to 3 ms; returns whether a backlog (a new window's worth, not the
        /// few sections normal play dirties) remains.</summary>
        public static bool Background()
        {
            var map = Find.CurrentMap;
            if (map == null || !Windows.IsWindow(map) || WindowCreation.Hidden(map)) return false;
            var w = map.GetComponent<Window>();
            if (w == null || !w.Initialized || w.Idle || w.Building) return false;
            var timer = Stopwatch.StartNew();
            FinishStrip(w, timer, 3);
            if (w.RecycledSections.Count > 0 || timer.Elapsed.TotalMilliseconds >= 3) return true;
            var view = Find.CameraDriver.CurrentViewRect;
            var center = view.Area > 0 ? view.CenterCell : (w.Group.FirstOrDefault()?.Position ?? Windows.Loaders(w).FirstOrDefault()?.Position ?? w.StartCell);
            int halfWidth = Math.Max(6 * Section.Size, view.Width / 2 + 2 * Section.Size);
            int halfHeight = Math.Max(5 * Section.Size, view.Height / 2 + 2 * Section.Size);
            // Only warm owned sections near the active camera view; offscreen maps and distant fogged
            // corners regenerate on demand when viewed instead of churning GBs of unused meshes.
            CollectDirty(w, center, halfWidth, halfHeight);
            for (int i = 0; i < dirtyScratch.Count; i++)
            {
                if (!Available()) break;
                Regenerate(dirtyScratch[i].section);
                if (timer.Elapsed.TotalMilliseconds >= 3) break;
            }
            return dirtyScratch.Count > 32;
        }
        public static IEnumerable<bool> Release(Map map)
        {
            QueueRelease(map);
            yield break;
        }
        /// <summary>Detaches section meshes synchronously (&lt;2 ms) so DeinitAndRemoveMap is non-blocking; destroys them in 2 ms idle slices.</summary>
        public static void QueueRelease(Map map)
        {
            var grid = sections(map.mapDrawer);
            if (grid == null) return;
            foreach (var section in grid)
            {
                if (section == null) continue;
                var layers = sectionLayers(section);
                for (int i = 0; i < layers.Count; i++)
                {
                    var subs = layers[i].subMeshes;
                    for (int k = 0; k < subs.Count; k++) if (subs[k].mesh != null) pendingMeshes.Enqueue(subs[k].mesh);
                    subs.Clear();
                }
                var dyn = sectionDynamic(section);
                for (int j = 0; j < dyn.Count; j++)
                {
                    var subs = dyn[j].subMeshes;
                    for (int k = 0; k < subs.Count; k++) if (subs[k].mesh != null) pendingMeshes.Enqueue(subs[k].mesh);
                    subs.Clear();
                }
                layers.Clear();
                dyn.Clear();
            }
        }
        public static bool ReleasePending(bool flush = false)
        {
            if (pendingMeshes.Count == 0) return false;
            var timer = Stopwatch.StartNew();
            while (pendingMeshes.Count > 0)
            {
                var mesh = pendingMeshes.Dequeue();
                if (mesh != null) UnityEngine.Object.Destroy(mesh);
                if (!flush && timer.Elapsed.TotalMilliseconds >= 2) return pendingMeshes.Count > 0;
            }
            return false;
        }
    }
}
