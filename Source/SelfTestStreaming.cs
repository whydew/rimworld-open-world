using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        // Measure from the original two-chunk recenter boundary, independently of
        // when the loader starts. A negative delay means the strip was ready early.
        public static IEnumerable<Func<bool>> Stream()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            var map = Find.CurrentMap;
            var w = map.GetComponent<Window>();
            var group = w.Group.Where(p => p.IsColonistPlayerControlled).ToList();
            if (!SelfTest.Check(w.Initialized && group.Count > 0, "stream: walkers on a live window")) yield break;
            int initialFogFrontier = FogFrontier(map);
            bool split = Windows.AutoSplit;
            Windows.AutoSplit = false;
            const int n = 6;
            int start = w.Center.x, ticks = Find.TickManager.TicksGame;
            var crossed = new double[n];
            var ready = new double[n];
            var dirtyAtCrossing = new int[n];
            var strips = new HashSet<Section>[n];
            double pause = 0, longest = 0, suspended = 0, previous = 0, worstFrame = 0;
            var clock = Stopwatch.StartNew();
            Window.AfterRecycle = (window, info) =>
            {
                int i = window.Center.x - start - 1;
                if (window != w || info.Dx != 1 || i < 0 || i >= n) return;
                strips[i] = StripSections(map, info);
                SelfTest.Check(info.GeneratedCells == w.Slots * 2500 && info.Leftovers == 0,
                    $"stream: strip {i + 1} replaced every slot with new ground");
            };
            try
            {
                w.WalkGroup(1, 0, n + 2);
                yield return Until(() =>
                {
                    KeepAlive(group);
                    double now = clock.Elapsed.TotalMilliseconds;
                    worstFrame = Math.Max(worstFrame, now - previous);
                    if (pause > 0 && !w.Transferring)
                    {
                        longest = Math.Max(longest, now - pause);
                        suspended += now - pause;
                        pause = 0;
                    }
                    if (pause == 0 && w.Transferring) pause = now;
                    previous = now;
                    int x = GlobalGrid.FloorDiv(group.Min(p => w.GlobalCell(p.Position).x), 50);
                    int last = GlobalGrid.FloorDiv(group.Max(p => w.GlobalCell(p.Position).x), 50);
                    int center = GlobalGrid.FloorDiv(x + last, 2);
                    for (int i = 0; i < n; i++)
                    {
                        if (crossed[i] == 0 && center >= start + i + 2)
                        {
                            crossed[i] = now;
                            dirtyAtCrossing[i] = strips[i]?.Count(WindowMeshes.Dirty) ?? -1;
                        }
                        if (ready[i] == 0 && strips[i] != null && !strips[i].Any(WindowMeshes.Dirty)) ready[i] = now;
                    }
                    return (!w.Walking && !Loading.Busy && (crossed[n - 1] == 0 || ready.All(t => t > 0))) ||
                        clock.Elapsed.TotalSeconds > 100;
                });
            }
            finally { Window.AfterRecycle = null; Windows.AutoSplit = split; }
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Info($"perf stream pausedMs={suspended:F1} longestMs={longest:F1} worstFrameMs={worstFrame:F1} wallMs={clock.Elapsed.TotalMilliseconds:F1} tps={(Find.TickManager.TicksGame - ticks) / clock.Elapsed.TotalSeconds:F1} privateMB={Process.GetCurrentProcess().PrivateMemorySize64 / 1048576}");
            for (int i = 0; i < n; i++)
                SelfTest.Info($"perf stream strip={i+1} crossMs={crossed[i]:F1} readyMs={ready[i]:F1} delayMs={ready[i]-crossed[i]:F1} dirtyAtCrossing={dirtyAtCrossing[i]}");
            SelfTest.Check(crossed.All(t => t > 0) && ready.All(t => t > 0), "stream: six crossings with clean incoming sections");
            SelfTest.Check(Enumerable.Range(0, n).Count(i => ready[i] > 0 && ready[i] < crossed[i]) >= 4,
                "stream: median strip ready before the group reaches the original trigger");
            var fogExamples = new List<IntVec3>();
            int fogFrontier = FogFrontier(map, fogExamples);
            SelfTest.Check(fogFrontier == 0, $"stream: no fog frontier (initial={initialFogFrontier}, final={fogFrontier}, examples={string.Join(", ", fogExamples)})");
            SelfTest.Check(w.Pending.Count == 0, $"stream: no pending slots (count={w.Pending.Count})");
        }
    }
}
