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
        // During a strip's visual pass retain invalidations even if the camera
        // draws the changed section and clears its dirty flags before unload.
        internal static Dictionary<Section, bool> PreparedImages;
        static int nextMap;
        static int budgetFrame = -1, regenerated, deferred;
        static double frameMs, worstFrameMs, worstSectionMs;
        static void Frame()
        {
            if (budgetFrame == Time.frameCount) return;
            worstFrameMs = Math.Max(worstFrameMs, frameMs);
            budgetFrame = Time.frameCount; frameMs = 0;
        }
        internal static bool Available() { Frame(); return Loading.Flushing || CylinderRender.CapturingChunk || frameMs < 6; }
        static bool Begin(Section section, out long started)
        {
            started = 0;
            if (Loading.Flushing || Current.ProgramState != ProgramState.Playing || !Windows.IsWindow(section.map)) return true;
            if (!Available()) { deferred++; return false; }
            if (PreparedImages?.ContainsKey(section) == true) PreparedImages[section] = false;
            started = Stopwatch.GetTimestamp(); return true;
        }
        static void End(long started)
        {
            if (started == 0) return;
            double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            frameMs += ms; regenerated++; worstSectionMs = Math.Max(worstSectionMs, ms);
            worstFrameMs = Math.Max(worstFrameMs, frameMs);
        }
        public static void ReportBudget()
        {
            Log.Message($"[OWTEST] perf meshBudget sections={regenerated} deferred={deferred} worstFrameMs={worstFrameMs:F1} worstSectionMs={worstSectionMs:F1}");
            if (SelfTest.Enabled) SelfTest.CheckTiming(worstFrameMs <= 351, $"loading: section regeneration worst frame {worstFrameMs:F1} ms <= 351 ms");
            regenerated = deferred = 0; worstFrameMs = worstSectionMs = 0;
        }
        // Both paths regenerate visible meshes: TryUpdate during MapUpdate, and dirty layers
        // during DrawSection (including wrap ghosts). Keep one budget across all maps and passes.
        [HarmonyPatch(typeof(Section), nameof(Section.TryUpdate))]
        static class Patch_UpdateBudget
        {
            static bool Prefix(Section __instance, CellRect view, out long __state, ref bool __result)
            {
                __state = 0;
                if (__instance.dirtyFlags == 0 || !__instance.CellRect.Overlaps(view)) return true;
                if (Begin(__instance, out __state)) return true;
                __result = false; return false;
            }
            static void Postfix(long __state) => End(__state);
        }
        [HarmonyPatch(typeof(Section), "RegenerateDirtyLayers")]
        static class Patch_DrawBudget
        {
            static bool Prefix(Section __instance, out long __state) => Begin(__instance, out __state);
            static void Postfix(long __state) => End(__state);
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
            if (Loading.Flushing) return;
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
            section.TryUpdate(section.CellRect);
        }
        // A 17-cell section can intersect at most two 50-cell slots on
        // each axis. Keep shared sections if even one corner is live.
        static bool TouchesOwnedSlot(Window w, CellRect rect)
        {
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
        public static IEnumerable<bool> Warm(Map map, IntVec3 center)
        {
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
            Log.Message($"[OWTEST] perf meshWarm sections={count} ms={total:F1} worstStepMs={worst:F1}");
        }
        internal static void FinishStrip(Window w, Stopwatch timer, double budgetMs)
        {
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
            var maps = Windows.All.Where(w => !WindowCreation.Hidden(w.map)).ToList();
            if (maps.Count == 0) return false;
            nextMap %= maps.Count;
            var w = maps[nextMap++];
            var timer = Stopwatch.StartNew();
            FinishStrip(w, timer, 3);
            if (w.RecycledSections.Count > 0 || timer.Elapsed.TotalMilliseconds >= 3) return true;
            var center = w.Group.FirstOrDefault()?.Position ?? Windows.Loaders(w).FirstOrDefault()?.Position ?? w.StartCell;
            // Leave unused sections dirty for on-demand drawing or the
            // incoming strip. Visible updates and explicit warming still run.
            var dirty = Ordered(w.map, center, w.Margin > 0 ? w : null).ToList();
            foreach (var section in dirty)
            {
                if (!Available()) break;
                Regenerate(section);
                if (timer.Elapsed.TotalMilliseconds >= 3) break;
            }
            return dirty.Count > 32;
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
