using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    // Keep frame samples in memory. Disk logging is limited to camera changes and the final report.
    sealed class ExpeditionMetrics
    {
        // Install only in the benchmark process. These timings include any GC pauses.
        public static void Install(Harmony harmony)
        {
            void Measure(Type target, string method, string end) =>
                harmony.Patch(AccessTools.DeclaredMethod(target, method),
                    prefix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(Begin)),
                    postfix: new HarmonyMethod(typeof(ExpeditionMetrics), end));
            Measure(typeof(TickManager), nameof(TickManager.TickManagerUpdate), nameof(EndSimulation));
            Measure(typeof(Map), nameof(Map.MapUpdate), nameof(EndMap));
            Measure(typeof(Loading), nameof(Loading.GameComponentUpdate), nameof(EndLoading));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(WorldRenderer), nameof(WorldRenderer.RegenerateLayersIfDirtyInLongEvent)),
                postfix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(PlanetQueued)));
        }
        static void PlanetQueued(bool __result)
        {
            if (__result && Active != null)
            {
                Active.Mark("generatingPlanet");
                Active.QueuedPlanet = true;
            }
        }
        public bool QueuedPlanet { get; private set; }
        static void Begin(out Sample? __state) => __state = StartSample();
        static void EndSimulation(Sample? __state) => __state?.End("simulation", false);
        static void EndMap(Sample? __state) => __state?.End("mapUpdate", false);
        static void EndLoading(Sample? __state) => __state?.End("loadingUpdate", false);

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
                double excess = Frames.Sum(ms => Math.Max(0, ms - 300));
                SelfTest.Info(FormattableString.Invariant($"expedition smoothness scope={scope} excessMs={excess:F3} excessMsPer10kTicks={excess * 10000 / Math.Max(1, Ticks):F3} allocatedMBPer10kTicks={Allocated * 10000 / Math.Max(1, Ticks):F2}"));
                SelfTest.Info(FormattableString.Invariant($"expedition metrics scope={scope} seconds={seconds:F3} frames={Frames.Count} ticks={Ticks} fps={Frames.Count / seconds:F2} tps={Ticks / seconds:F2} wallMsPerTick={seconds * 1000 / Math.Max(1, Ticks):F3} p50Ms={Percentile(.5):F2} p95Ms={Percentile(.95):F2} p99Ms={Percentile(.99):F2} worstMs={Frames.Last():F2} over40={Frames.Count(f => f > 40)} over100={Frames.Count(f => f > 100)} over300={Frames.Count(f => f > 300)} gen0={Gen0} gen1={Gen1} gen2={Gen2} gcPauseMs={Pause:F2} allocatedMB={Allocated:F1} peakManagedMB={Managed:F1} peakPrivateMB={Private:F1} peakWorkingMB={Working:F1}"));
            }
        }

        // Marks accumulate until the next sample, even when a long event skips updates.
        public static ExpeditionMetrics Active { get; private set; }
        readonly HashSet<string> marks = new();
        readonly List<string> details = new(64);
        readonly List<double> stalls = new(32);
        int lastFrame = Time.frameCount;
        public ExpeditionMetrics() => Active = this;
        public void Mark(string op) => marks.Add(op);
        int replaced, identical;
        public void ReplacingImage(byte[] previous, byte[] next)
        {
            replaced++;
            if (previous.AsSpan().SequenceEqual(next)) identical++;
        }

        sealed class Cost
        {
            public int Count;
            public long Bytes;
            public double Ms, IntervalMs;
        }
        readonly Dictionary<string, Cost> costs = new();
        internal readonly struct Sample
        {
            readonly long start, bytes;
            public Sample()
            {
                start = Stopwatch.GetTimestamp();
                bytes = GC.GetAllocatedBytesForCurrentThread();
            }
            public void End(string name, bool mark = true)
            {
                long delta = GC.GetAllocatedBytesForCurrentThread() - bytes;
                double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var meter = Active;
                if (mark) meter.Mark(name);
                if (name == "locationCount")
                    meter.details.Add(FormattableString.Invariant($"expedition location count tick={Find.TickManager.TicksGame} ms={elapsed:F3}"));
                if (!meter.costs.TryGetValue(name, out var cost)) meter.costs.Add(name, cost = new Cost());
                cost.Count++;
                cost.Bytes += delta;
                cost.Ms += elapsed;
                cost.IntervalMs += elapsed;
            }
        }
        internal static Sample? StartSample() => Active == null ? null : new Sample();

        long blocking = GC.GetGCMemoryInfo(GCKind.FullBlocking).Index;
        long background = GC.GetGCMemoryInfo(GCKind.Background).Index;
        void ObserveCollection(GCKind kind, ref long previous, string phase, int tick)
        {
            var info = GC.GetGCMemoryInfo(kind);
            if (info.Index == previous) return;
            previous = info.Index;
            var store = ChunkStore.Current;
            details.Add(FormattableString.Invariant($"expedition collection kind={kind} index={previous} phase={phase} tick={tick} liveMB={(info.HeapSizeBytes - info.FragmentedBytes) / 1048576d:F1} fragmentedMB={info.FragmentedBytes / 1048576d:F1} loadMB={info.MemoryLoadBytes / 1048576d:F1} thresholdMB={info.HighMemoryLoadThresholdBytes / 1048576d:F1} windows={Windows.All.Count} snapshots={store.Snapshots.Count} frozen={store.FrozenTiles.Count} pendingMeshes={WindowMeshes.PendingMeshCount}"));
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
            double ms = (now - last) * 1000;
            if (ms > 300)
            {
                stalls.Add(ms);
                string ops = marks.Count == 0 ? "unknown" : string.Join(",", marks);
                double Interval(string name) => costs.TryGetValue(name, out var cost) ? cost.IntervalMs : 0;
                details.Add(FormattableString.Invariant($"expedition stall from={lastFrame} to={Time.frameCount} ms={ms:F4} phase={phase} view={view} tick={tick} ticks={tick - ticks} windows={Windows.All.Count} ops={ops} allocatedBytes={allocated - bytes} gcPauseMs={currentPause - pause:F2} gen2={gen2 - g2} simulationMs={Interval("simulation"):F2} mapMs={Interval("mapUpdate"):F2} loadingMs={Interval("loadingUpdate"):F2}"));
            }
            foreach (var cost in costs.Values) cost.IntervalMs = 0;
            marks.Clear();
            lastFrame = Time.frameCount;
            double priv = 0, working = 0, managed = 0;
            if (now - lastMemory >= 1 || gen2 != g2)
            {
                ObserveCollection(GCKind.FullBlocking, ref blocking, phase, tick);
                ObserveCollection(GCKind.Background, ref background, phase, tick);
                using var proc = Process.GetCurrentProcess();
                priv = proc.PrivateMemorySize64 / 1048576d;
                working = proc.WorkingSet64 / 1048576d;
                managed = GC.GetTotalMemory(false) / 1048576d;
                lastMemory = now;
            }
            void Record(string scope)
            {
                if (!stats.TryGetValue(scope, out var b)) stats.Add(scope, b = new Bucket());
                b.Frames.Add(ms);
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
            if (phase == "normal") Record("normal_" + view);
            last = now; ticks = tick; bytes = allocated; pause = currentPause;
            g0 = gen0; g1 = gen1; g2 = gen2;
        }
        public void Report()
        {
            Active = null;
            foreach (var line in details) SelfTest.Info(line);
            SelfTest.Info($"expedition cost scope=frozenImages replaced={replaced} identical={identical}");
            foreach (var (name, cost) in costs)
                SelfTest.Info(FormattableString.Invariant($"expedition cost scope={name} calls={cost.Count} threadMB={cost.Bytes / 1048576d:F2} wallMs={cost.Ms:F2}"));
            var frames = stats["all"].Frames;
            SelfTest.Check(costs.ContainsKey("simulation") && costs.ContainsKey("mapUpdate") && costs.ContainsKey("loadingUpdate"),
                "expedition simulation, map and loading timings recorded");
            SelfTest.Check(stalls.Count == frames.Count(ms => ms > 300) &&
                (stalls.Count == 0 || stalls.Max() == frames.Max()), $"expedition stall coverage records={stalls.Count}");
            foreach (var pair in stats) pair.Value.Report(pair.Key);
        }
    }
}
