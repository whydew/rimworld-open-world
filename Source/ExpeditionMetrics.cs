using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Verse;

namespace OpenWorld
{
    // Keep frame samples in memory. Disk logging is limited to camera changes and the final report.
    sealed class ExpeditionMetrics
    {
        sealed class Bucket
        {
            public readonly List<double> Frames = new();
            public int Ticks, Gen0, Gen1, Gen2;
            public double Allocated, Pause, Private, Working, Managed;
            public void Report(string scope)
            {
                if (Frames.Count == 0) return;
                Frames.Sort();
                double Percentile(double p) => Frames[(int)Math.Ceiling(Frames.Count * p) - 1];
                double seconds = Frames.Sum() / 1000;
                SelfTest.Info(FormattableString.Invariant($"expedition metrics scope={scope} seconds={seconds:F3} frames={Frames.Count} ticks={Ticks} fps={Frames.Count / seconds:F2} tps={Ticks / seconds:F2} wallMsPerTick={seconds * 1000 / Math.Max(1, Ticks):F3} p50Ms={Percentile(.5):F2} p95Ms={Percentile(.95):F2} p99Ms={Percentile(.99):F2} worstMs={Frames.Last():F2} over40={Frames.Count(f => f > 40)} over100={Frames.Count(f => f > 100)} over300={Frames.Count(f => f > 300)} gen0={Gen0} gen1={Gen1} gen2={Gen2} gcPauseMs={Pause:F2} allocatedMB={Allocated:F1} peakManagedMB={Managed:F1} peakPrivateMB={Private:F1} peakWorkingMB={Working:F1}"));
            }
        }

        readonly Dictionary<string, Bucket> stats = new();
        readonly Stopwatch timer = Stopwatch.StartNew();
        double last, lastMemory = -1, pause = GC.GetTotalPauseDuration().TotalMilliseconds;
        long bytes = GC.GetTotalAllocatedBytes();
        int ticks = Find.TickManager.TicksGame, g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        public double Seconds => timer.Elapsed.TotalSeconds;
        public void Frame(string phase, string view)
        {
            double now = Seconds, currentPause = GC.GetTotalPauseDuration().TotalMilliseconds;
            long allocated = GC.GetTotalAllocatedBytes();
            int tick = Find.TickManager.TicksGame, gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
            double priv = 0, working = 0, managed = 0;
            if (now - lastMemory >= 1)
            {
                using var proc = Process.GetCurrentProcess();
                priv = proc.PrivateMemorySize64 / 1048576d;
                working = proc.WorkingSet64 / 1048576d;
                managed = GC.GetTotalMemory(false) / 1048576d;
                lastMemory = now;
            }
            void Record(string scope)
            {
                if (!stats.TryGetValue(scope, out var b)) stats.Add(scope, b = new Bucket());
                b.Frames.Add((now - last) * 1000);
                b.Ticks += tick - ticks;
                b.Gen0 += gen0 - g0; b.Gen1 += gen1 - g1; b.Gen2 += gen2 - g2;
                b.Pause += currentPause - pause;
                b.Allocated += (allocated - bytes) / 1048576d;
                b.Private = Math.Max(b.Private, priv);
                b.Working = Math.Max(b.Working, working);
                b.Managed = Math.Max(b.Managed, managed);
            }
            Record("all");
            Record(phase);
            Record(view);
            last = now; ticks = tick; bytes = allocated; pause = currentPause;
            g0 = gen0; g1 = gen1; g2 = gen2;
        }
        public void Report()
        {
            foreach (var pair in stats) pair.Value.Report(pair.Key);
        }
    }
}
