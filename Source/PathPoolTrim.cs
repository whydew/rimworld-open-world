using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using OpenWorld.Perf;
using Verse;

namespace OpenWorld
{
    // Vanilla PathFinder schedules every queued path request in one tick and pools each request's native buffers
    // (about 8.4 MB per request on a 750x750 window: a NativeList sized to every cell, plus per-cell grids).
    // The pools never shrink, so a burst of ~300 requests after a merge or window creation left ~2.6 GB pinned.
    // Pooled entries are idle (in-flight ones sit in scheduledPathJobs), so disposing the surplus between ticks is safe.
    static class PathPoolTrim
    {
        const int Keep = 16;
        static readonly System.Reflection.FieldInfo[] pools = new[] { "pathJobOutputs", "pathUniqueStates", "gridJobOutputs" }
            .Select(name => AccessTools.Field(typeof(PathFinder), name)).ToArray();
        public static void Trim(Map map)
        {
            if (map.pathFinder == null) return;
            var queues = pools.Select(f => (ICollection)f.GetValue(map.pathFinder)).ToList();
            if (queues.All(q => q.Count <= Keep)) return;
            long before = PerfProbe.TrackedNativeBytes(); int trimmed = 0;
            foreach (var queue in queues)
            {
                var dequeue = queue.GetType().GetMethod("Dequeue");
                while (queue.Count > Keep) { ((IDisposable)dequeue.Invoke(queue, null)).Dispose(); trimmed++; }
            }
            if (trimmed > 0) Perf.TestLog.Trace($"[OWTEST] perf pathPoolTrim map={map.uniqueID} entries={trimmed} freedMB={(before - PerfProbe.TrackedNativeBytes()) / 1048576d:F1}");
        }
    }
}
