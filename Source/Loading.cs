using System;
using System.Runtime;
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
            public int Count, Frames, LastFrame = -1;
            public double Worst, Total;
        }
        readonly Queue<Job> jobs = new Queue<Job>();
        static Loading Instance => Current.Game?.GetComponent<Loading>();
        public Loading(Game game) { }
        public static bool Busy => Instance?.jobs.Count > 0;
        public static bool Flushing { get; private set; }
        public static bool ForWindow(Window w) => Instance?.jobs.Any(j => j.Owner == w) == true;
        public static void Enqueue(string op, Window owner, IEnumerable<bool> steps, Action<int, double> finished = null)
            => Instance.jobs.Enqueue(new Job { Op = op, Owner = owner, Steps = steps.GetEnumerator(), Finished = finished });
        bool Step()
        {
            var job = jobs.Peek();
            if (job.LastFrame != Time.frameCount) { job.LastFrame = Time.frameCount; job.Frames++; }
            PerfProbe.Hitch(job.Op);
            var timer = Stopwatch.StartNew();
            bool more = job.Steps.MoveNext();
            double ms = timer.Elapsed.TotalMilliseconds;
            job.Worst = Math.Max(job.Worst, ms); job.Total += ms;
            if (ms > 100) Log.Message($"[OWTEST] perf slowstep op={job.Op} step={job.Count} ms={ms:F1}");
            if (more) job.Count++;
            else
            {
                jobs.Dequeue(); job.Steps.Dispose();
                // Completion callbacks carry self-test hooks; that frame is script work, not a loading hitch.
                if (SelfTest.Enabled) PerfProbe.ScriptWorkThisFrame();
                job.Finished?.Invoke(job.Count, job.Worst);
                if (job.Op != "recycle") Log.Message($"[OWTEST] perf {job.Op} ms={job.Total:F1} steps={job.Count} worstStepMs={job.Worst:F1}");
                if (SelfTest.Enabled)
                {
                    WindowMeshes.ReportBudget();
                    SelfTest.CheckTiming(job.Worst <= 351, $"loading: {job.Op} worst step {job.Worst:F1} ms <= 351 ms");
                    string errors = Windows.CheckOwnership();
                    SelfTest.Check(errors.Length == 0, $"loading: {job.Op} ownership " + (errors.Length == 0 ? "OK" : errors));
                }
                Log.Message($"[OWTEST] perf job op={job.Op} steps={job.Count} frames={job.Frames} wallMs={job.Wall.Elapsed.TotalMilliseconds:F1} worstStepMs={job.Worst:F1}");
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
        public override void GameComponentUpdate()
        {
            if (Current.ProgramState != ProgramState.Playing || LongEventHandler.AnyEventNowOrWaiting) return;
            if (settleFrames > 0) { settleFrames--; return; }
            // Loading jobs, and the section mesh backlog a job leaves, allocate heavily on a ~4 GB heap, where a blocking
            // gen-2 collection paused 0.8-2.2 s. Ask for background gen-2 collections only then: the mode costs ~15% ms/tick
            // in normal play, which also keeps some sections dirty. So the backlog ends when it first clears (held 10 frames,
            // as Background serves one window per frame in turn) or after 30 s.
            if (jobs.Count > 0) { backlogStart = Time.realtimeSinceStartup; backlogUntil = Time.frameCount + 10; }
            var latency = jobs.Count > 0 || (Time.frameCount < backlogUntil && Time.realtimeSinceStartup - backlogStart < 30f)
                ? GCLatencyMode.SustainedLowLatency : GCLatencyMode.Interactive;
            if (GCSettings.LatencyMode != latency) GCSettings.LatencyMode = latency;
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
