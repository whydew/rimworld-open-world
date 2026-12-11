using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using Verse;

namespace OpenWorld
{
    static class WindowMeshes
    {
        static readonly AccessTools.FieldRef<MapDrawer, Section[,]> sections = AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections");
        static readonly AccessTools.FieldRef<Section, bool> anyDirty = AccessTools.FieldRefAccess<Section, bool>("anyLayerDirty");
        static int nextMap;
        static bool Dirty(Section section) => section.dirtyFlags != 0 || anyDirty(section);
        static void Regenerate(Section section)
        {
            // RegenerateAllLayers/RegenerateDirtyLayers leave layer.Dirty set in 1.7. TryUpdate with
            // an overlapping view clears layer.Dirty, anyLayerDirty AND dirtyFlags. Lazy sections may
            // already have consumed their flags outside the view; give those a full update explicitly.
            if (anyDirty(section)) section.dirtyFlags = ulong.MaxValue;
            section.TryUpdate(section.CellRect);
        }
        static IEnumerable<Section> Ordered(Map map, IntVec3 center)
        {
            var grid = sections(map.mapDrawer);
            if (grid == null) return Enumerable.Empty<Section>();
            int Delta(int a, int b, int size) { int d = Math.Abs(a - b); return Math.Min(d, size - d); }
            return grid.Cast<Section>().Where(s => s != null && Dirty(s)).OrderBy(s =>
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
                timer.Restart(); Regenerate(section); warmed.Add(section);
                double ms = timer.Elapsed.TotalMilliseconds; total += ms; worst = Math.Max(worst, ms); count++;
                yield return true;
            }
            if (SelfTest.Enabled) SelfTest.Check(warmed.All(s => !Dirty(s)), "loading: warmed arrival sections have clean mesh flags");
            Log.Message($"[OWTEST] perf meshWarm sections={count} ms={total:F1} worstStepMs={worst:F1}");
        }
        public static void Background()
        {
            var maps = Windows.All.Where(w => !WindowCreation.Hidden(w.map)).ToList();
            if (maps.Count == 0) return;
            nextMap %= maps.Count;
            var w = maps[nextMap++];
            var center = w.Group.FirstOrDefault()?.Position ?? Windows.Loaders(w).FirstOrDefault()?.Position ?? w.StartCell;
            var timer = Stopwatch.StartNew();
            foreach (var section in Ordered(w.map, center))
            {
                Regenerate(section);
                if (timer.Elapsed.TotalMilliseconds >= 3) break;
            }
        }
        public static IEnumerable<bool> Release(Map map)
        {
            var grid = sections(map.mapDrawer);
            if (grid == null) yield break;
            // Section.Dispose clears both lists; vanilla's subsequent Dispose is safe and does no work.
            int count = 0;
            foreach (var section in grid)
            {
                section?.Dispose();
                if (++count % 4 == 0) yield return true;
            }
        }
    }
}
