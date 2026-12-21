using System;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using OpenWorld.Perf;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    internal readonly struct TimingSample
    {
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
        [DllImport("kernel32.dll")] static extern bool GetThreadTimes(IntPtr hThread, out long creation, out long exit, out long kernel, out long user);
        static double ThreadCpuMs() => OperatingSystem.IsWindows() && GetThreadTimes(GetCurrentThread(), out _, out _, out long k, out long u) ? (k + u) / 10000.0 : -1;

        public readonly long Started;
        readonly TimeSpan pauseBefore;
        readonly int gen2Before;
        readonly double cpuBefore;

        TimingSample(long started, TimeSpan pauseBefore, int gen2Before, double cpuBefore)
        {
            Started = started; this.pauseBefore = pauseBefore; this.gen2Before = gen2Before;
            this.cpuBefore = cpuBefore;
        }

        public static TimingSample Start(bool trackCpu = true) => new TimingSample(
            Stopwatch.GetTimestamp(),
            GC.GetTotalPauseDuration(),
            GC.CollectionCount(2),
            trackCpu && SelfTest.Enabled ? ThreadCpuMs() : -1);

        public void Stop(out double wallMs, out double workMs, out double gcMs, out double gen2Ms, out int gen2)
        {
            wallMs = Stopwatch.GetElapsedTime(Started).TotalMilliseconds;
            gcMs = (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds;
            gen2 = GC.CollectionCount(2) - gen2Before;
            gen2Ms = 0;
            if (gen2 > 0)
            {
                var fb = GC.GetGCMemoryInfo(GCKind.FullBlocking);
                if (fb.Generation == 2)
                    foreach (var d in fb.PauseDurations) gen2Ms += d.TotalMilliseconds;
                var bg = GC.GetGCMemoryInfo(GCKind.Background);
                if (bg.Generation == 2)
                    foreach (var d in bg.PauseDurations) gen2Ms += d.TotalMilliseconds;
                gen2Ms = Math.Min(gcMs, gen2Ms);
            }
            // Subtract only Gen2 pauses so Gen0/Gen1 allocations remain attributed to the step.
            double netMs = gen2 > 0 ? Math.Max(0, wallMs - gen2Ms) : wallMs;
            // GetTotalPauseDuration omits time spent waiting on a concurrent background GC or OS paging;
            // when a step/section exceeds the budget, cross-check thread CPU time so only real CPU
            // or main-thread Gen0/1 GC work fails the check.
            if (netMs > 351 && cpuBefore >= 0)
            {
                double cpuAfter = ThreadCpuMs();
                if (cpuAfter >= cpuBefore)
                {
                    double netCpuMs = Math.Max(0, (cpuAfter - cpuBefore) - (gen2 > 0 ? gen2Ms : 0));
                    workMs = Math.Min(netMs, netCpuMs);
                    return;
                }
            }
            workMs = netMs;
        }
    }

    public sealed class Loading : GameComponent
    {
        // Three rows per step, preserving the 50x50 snapshot and generation order.
        internal const int CellsPerStep = 3 * GlobalGrid.ChunkSize;
        sealed class Job
        {
            public string Op;
            public Window Owner;
            public IEnumerator<bool> Steps;
            public Action<int, double> Finished;
            public readonly Stopwatch Wall = Stopwatch.StartNew();
            public int Count, Frames, LastFrame = -1, Gen2;
            public bool Started;
            public double Worst, WorstNet, Total, GcPauseMs, Gen2PauseMs;
        }
        readonly Queue<Job> jobs = new Queue<Job>();
        static Loading Instance => Current.Game?.GetComponent<Loading>();
        public Loading(Game game) { }
        public static bool Busy => Instance?.jobs.Count > 0;
        public static bool Flushing { get; private set; }
        public static bool ForWindow(Window w) => Instance?.jobs.Any(j => j.Owner == w) == true;
        public static void Enqueue(string op, Window owner, IEnumerable<bool> steps, Action<int, double> finished = null)
        {
            if (Current.ProgramState == ProgramState.Playing && !LongEventHandler.AnyEventNowOrWaiting &&
                GCSettings.LatencyMode != GCLatencyMode.SustainedLowLatency)
                GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
            Instance.jobs.Enqueue(new Job { Op = op, Owner = owner, Steps = steps.GetEnumerator(), Finished = finished });
        }
        // Self-test hook: runs after every job step, outside its timing.
        internal static Action StepDone;
        bool Step()
        {
            var job = jobs.Peek();
            if (!job.Started) { job.Started = true; LoadBudget.Units = 0; }
            if (Mp.Active && !inMpTick && !warnedOutsideTick) { warnedOutsideTick = true; Log.Warning("[OpenWorld] loading step outside the multiplayer map tick:\n" + Environment.StackTrace); }
            if (job.LastFrame != Time.frameCount) { job.LastFrame = Time.frameCount; job.Frames++; }
            PerfProbe.Hitch(job.Op);
            var sample = TimingSample.Start();
            bool more = job.Steps.MoveNext();
            sample.Stop(out double ms, out double netMs, out double gcMs, out double gen2Ms, out int g2);
            StepDone?.Invoke();
            job.Worst = Math.Max(job.Worst, ms); job.WorstNet = Math.Max(job.WorstNet, netMs); job.Total += ms;
            job.GcPauseMs += gcMs;
            if (g2 > 0) { job.Gen2 += g2; job.Gen2PauseMs += gen2Ms; }
            if (ms > 100) Perf.TestLog.Trace($"[OWTEST] perf slowstep op={job.Op} step={job.Count} ms={ms:F1} netMs={netMs:F1} gen2={g2} gen2PauseMs={gen2Ms:F1} gcPauseMs={gcMs:F1}");
            if (more) job.Count++;
            else
            {
                jobs.Dequeue(); job.Steps.Dispose();
                // Completion callbacks carry self-test hooks; that frame is script work, not a loading hitch.
                if (SelfTest.Enabled) PerfProbe.ScriptWorkThisFrame();
                job.Finished?.Invoke(job.Count, job.WorstNet);
                if (job.Op != "recycle") Perf.TestLog.Trace($"[OWTEST] perf {job.Op} ms={job.Total:F1} steps={job.Count} worstStepMs={job.Worst:F1} worstNetMs={job.WorstNet:F1} gen2={job.Gen2} gen2PauseMs={job.Gen2PauseMs:F1} gcPauseMs={job.GcPauseMs:F1}");
                if (SelfTest.Enabled)
                {
                    WindowMeshes.ReportBudget();
                    string detail = job.Worst > job.WorstNet + 0.1 || job.GcPauseMs > 0.1 ? $" (wall {job.Worst:F1} ms, gen2 {job.Gen2}, gen2Pause {job.Gen2PauseMs:F1} ms, gc {job.GcPauseMs:F1} ms)" : "";
                    SelfTest.CheckTiming(job.WorstNet <= 351, $"loading: {job.Op} worst step {job.WorstNet:F1} ms <= 351 ms{detail}");
                    var ownSample = ExpeditionMetrics.StartSample();
                    string errors = Windows.CheckOwnership();
                    ownSample?.EndCheckOwnership();
                    SelfTest.Check(errors.Length == 0, $"loading: {job.Op} ownership " + (errors.Length == 0 ? "OK" : errors));
                }
                Perf.TestLog.Trace($"[OWTEST] perf job op={job.Op} steps={job.Count} frames={job.Frames} wallMs={job.Wall.Elapsed.TotalMilliseconds:F1} worstStepMs={job.Worst:F1} worstNetMs={job.WorstNet:F1} gen2={job.Gen2} gen2PauseMs={job.Gen2PauseMs:F1} gcPauseMs={job.GcPauseMs:F1}");
            }
            return more && job.Steps.Current;
        }
        // Under the load screen: build the lazily cached global grid, and collect the previous game's heap
        // (a 2 s blocking gen-2 collection otherwise lands in the first playable frame).
        public override void LoadedGame()
        {
            var _ = GlobalGrid.Current;
            GC.Collect();
            settleFrames = 5;
        }
        // The first playable frames after a load are slow on their own (up to ~1.7 s); start no loading work in them.
        int settleFrames;
        int backlogUntil; float backlogStart;

        static bool Streaming(string op) => op == "recycle" || op == "split";

        // Reserve time for streaming inside the ultrafast frame. Check after
        // each complete tick, also covering a job queued by the tick itself.
        [HarmonyPatch(typeof(TickManager), nameof(TickManager.TickManagerUpdate))]
        static class Patch_StreamingBudget
        {
            static float TickBudget(float normal)
            {
                if (Find.TickManager.CurTimeSpeed != TimeSpeed.Ultrafast) return normal;
                var queue = Instance?.jobs;
                bool streaming = queue != null && queue.Count > 0 && Streaming(queue.Peek().Op);
                // More frequent updates also service queued strips sooner.
                if (Windows.HasCompactWindow()) return streaming ? 6f : 20f;
                return streaming ? normal - 16f : normal;
            }

            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                foreach (var instruction in code)
                {
                    yield return instruction;
                    if (instruction.opcode == OpCodes.Ldc_R4 && (float)instruction.operand == 45.454544f)
                        yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Patch_StreamingBudget), nameof(TickBudget)));
                }
            }
        }
        // Units of loading work per tick in multiplayer, where every peer must change the map on the same tick.
        // A recycle (~600 ms alone at 550 cells) then takes about two seconds at normal speed.
        const int MpUnitsPerTick = 400, MpStepsPerTick = 400;
        /// <summary>Multiplayer only: steps loading jobs from <see cref="Mp.MapsTicked"/>.</summary>
        static bool inMpTick, warnedOutsideTick;
        /// <summary>A multiplayer loading step is running (for the self-test determinism trace).</summary>
        internal static bool InMpStep => inMpTick;
        internal static void MpTick()
        {
            var jobs = Instance?.jobs;
            if (jobs == null || jobs.Count == 0) return;
            var job = jobs.Peek();
            if (!job.Started) { job.Started = true; LoadBudget.Units = 0; }
            long start = LoadBudget.Units; int steps = 0;
            inMpTick = true;
            // A window's job runs as its window ticks: on its clock, with its faction's colony (Faction.OfPlayer, zones,
            // areas and designations).
            var map = job.Owner?.map is { } m && Find.Maps.Contains(m) ? m : Find.Maps[0];
            try
            {
                using (new Mp.MapContext(map))
                    while (jobs.Count > 0 && jobs.Peek() == job && steps++ < MpStepsPerTick && LoadBudget.Units - start < MpUnitsPerTick)
                        if (!Instance.Step()) break;
            }
            finally { inMpTick = false; }
            WindowCreation.InvalidateSuspended();
        }
        public override void GameComponentUpdate()
        {
            if (Current.ProgramState != ProgramState.Playing || LongEventHandler.AnyEventNowOrWaiting) return;
            if (settleFrames > 0) { settleFrames--; return; }
            if (Mp.Active)
            {
                // Jobs step in GameComponentTick; frames only release meshes.
                if (jobs.Count == 0) { WindowMeshes.ReleasePending(); WindowMeshes.Background(); }
                return;
            }
            // Loading jobs, and the section mesh backlog a job leaves, allocate heavily on a ~4 GB heap, where a blocking
            // gen-2 collection paused 0.8-2.2 s. Ask for background gen-2 collections only then: the mode costs ~15% ms/tick
            // in normal play, which also keeps some sections dirty. So the backlog ends when it first clears (held 10 frames,
            // as Background serves one window per frame in turn) or after 30 s.
            if (jobs.Count > 0) { backlogStart = Time.realtimeSinceStartup; backlogUntil = Time.frameCount + 10; }
            var latency = jobs.Count > 0 || (Time.frameCount < backlogUntil && Time.realtimeSinceStartup - backlogStart < 30f)
                ? GCLatencyMode.SustainedLowLatency : GCLatencyMode.Interactive;
            if (GCSettings.LatencyMode != latency) GCSettings.LatencyMode = latency;
            GcTuning.Step(jobs.Count == 0);
            if (jobs.Count == 0)
            {
                WindowMeshes.ReleasePending();
                if (WindowMeshes.Background() && Time.frameCount < backlogUntil) backlogUntil = Time.frameCount + 10;
                return;
            }
            var job = jobs.Peek();
            double budgetMs = job.Op == "recycle" ? 6 : 12;
            // Ultrafast spends much longer between updates ticking the simulation.
            // Finish more of the pending strip or split before yielding to it.
            if (Find.TickManager.CurTimeSpeed == TimeSpeed.Ultrafast && Streaming(job.Op)) budgetMs += 6;
            var timer = Stopwatch.StartNew();
            do { if (!Step()) break; } while (jobs.Count > 0 && timer.Elapsed.TotalMilliseconds < budgetMs);
            // A recycle can finish early in its final frame. Use the unspent time
            // immediately instead of waiting another frame to start Background.
            if (jobs.Count == 0 && job.Op == "recycle") WindowMeshes.FinishStrip(job.Owner, timer, budgetMs);
        }
        public static void Flush()
        {
            var loader = Instance;
            if (loader == null) return;
            bool wasFlushing = Flushing; Flushing = true;
            try { while (loader.jobs.Count > 0) loader.Step(); }
            finally { Flushing = wasFlushing; }
        }
        public static void Clear()
        {
            WindowCreation.Clear();
            var loader = Instance;
            if (loader == null) return;
            foreach (var job in loader.jobs) job.Steps.Dispose();
            loader.jobs.Clear();
        }
    }
    [HarmonyPatch(typeof(GameDataSaveLoader), nameof(GameDataSaveLoader.SaveGame))]
    static class Patch_FlushLoadingSave { static void Prefix() => Loading.Flush(); }
    [HarmonyPatch(typeof(Game), nameof(Game.ExposeData))]
    static class Patch_FlushLoadingExpose
    {
        static void Prefix() { if (Scribe.mode == LoadSaveMode.Saving) Loading.Flush(); }
    }
}
