using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace OpenWorld.Perf
{
    public static class PerfProbe
    {
        static readonly Stopwatch clock = Stopwatch.StartNew();
        static double lastFrameMs;
        static int lastFrame = -1;
        static bool previousPlaying, sampleFrames;
        static int frames;
        static double worstFrameMs;
        const float CameraZoom = 30f;
        public static double RunWorstFrameMs { get; private set; }
        sealed class HitchStats { public int Frames; public double Worst; }
        static readonly Dictionary<string, HitchStats> hitches = new Dictionary<string, HitchStats>();
        static readonly Dictionary<int, HashSet<string>> hitchFrames = new Dictionary<int, HashSet<string>>();
        static int pendingFrame = -1;
        static double pendingDelta, pendingGcMs, lastGcMs; static int pendingGen2, lastGen2, lastGen0;
        public static void Hitch(string op)
        {
            // The start map generates on a worker thread; frames are counted on the main thread only.
            if (!UnityData.IsInMainThread) return;
            ExpeditionMetrics.Active?.Mark(op);
            if (!hitches.ContainsKey(op)) hitches.Add(op, new HitchStats());
            if (!hitchFrames.TryGetValue(Time.frameCount, out var ops)) hitchFrames.Add(Time.frameCount, ops = new HashSet<string>());
            ops.Add(op);
        }
        static int lastScriptFrame = -10;
        /// <summary>The self-test script did work this frame (fixtures, forced saves): the next frame is not a loading hitch.</summary>
        public static void ScriptWork() => lastScriptFrame = Time.frameCount;
        // Self-test work run inside the current frame (before this frame's hook), e.g. job-completion checks.
        static int scriptFrameNow = -10;
        public static void ScriptWorkThisFrame() => scriptFrameNow = Time.frameCount;
        public static bool Ready => Current.ProgramState == ProgramState.Playing &&
            Find.CurrentMap != null && !LongEventHandler.AnyEventNowOrWaiting;

        public static void OnFrame()
        {
            if (ExpeditionMetrics.Active is { } meter)
            {
                if (scriptFrameNow == Time.frameCount || lastScriptFrame == Time.frameCount - 1) meter.Mark("script");
                if (LongEventHandler.AnyEventNowOrWaiting || LongEventHandler.ShouldWaitForEvent) meter.Mark("longEvent");
            }
            // Root.Update runs job steps before this hook, so the frame that just ended is attributed to marks made in it.
            // A test-script step runs after this hook; the next frame then also holds script work and isn't a loading hitch.
            if (pendingFrame >= 0)
            {
                if (hitchFrames.TryGetValue(pendingFrame, out var ops) && lastScriptFrame != pendingFrame - 1 && scriptFrameNow != pendingFrame)
                {
                    foreach (string op in ops) { var stats = hitches[op]; stats.Frames++; stats.Worst = Math.Max(stats.Worst, pendingDelta); }
                    if (pendingDelta > 300) TestLog.Trace(string.Format(CultureInfo.InvariantCulture, "[OWTEST] perf slowframe ms={0:F1} ops={1} gcPauseMs={2:F1} gen2={3}", pendingDelta, string.Join(",", ops), pendingGcMs, pendingGen2));
                }
                pendingFrame = -1;
            }
            foreach (int frame in hitchFrames.Keys.Where(f => f < Time.frameCount - 1).ToList()) hitchFrames.Remove(frame);
            double now = clock.Elapsed.TotalMilliseconds;
            double gcMs = GC.GetTotalPauseDuration().TotalMilliseconds; int gen2 = GC.CollectionCount(2);
            bool playing = Current.ProgramState == ProgramState.Playing && !LongEventHandler.AnyEventNowOrWaiting;
            if (playing && previousPlaying && Time.frameCount == lastFrame + 1)
            {
                double delta = now - lastFrameMs;
                pendingFrame = Time.frameCount; pendingDelta = delta; pendingGcMs = gcMs - lastGcMs; pendingGen2 = gen2 - lastGen2;
                RunWorstFrameMs = Math.Max(RunWorstFrameMs, delta);
                if (sampleFrames)
                {
                    frames++;
                    worstFrameMs = Math.Max(worstFrameMs, delta);
                    if (delta > 40) TestLog.Trace(string.Format(CultureInfo.InvariantCulture, "[OWTEST] perf probeframe ms={0:F1} gcPauseMs={1:F1} gen0={2} gen2={3} jobs={4}",
                        delta, gcMs - lastGcMs, GC.CollectionCount(0) - lastGen0, gen2 - lastGen2, hitchFrames.ContainsKey(Time.frameCount) || hitchFrames.ContainsKey(Time.frameCount - 1)));
                }
            }
            lastFrameMs = now; lastGcMs = gcMs; lastGen2 = gen2; lastGen0 = GC.CollectionCount(0);
            lastFrame = Time.frameCount;
            previousPlaying = playing;
        }

        /// <summary>Bytes of native allocations Waylith's allocator still tracks (Unity.Collections and similar); -1 if unknown.</summary>
        public static long TrackedNativeBytes()
        {
            try
            {
                var type = Type.GetType("Waylith.Runtime.NativeAllocationRuntime, Waylith");
                var table = (System.Collections.IDictionary)type.GetField("Allocations", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).GetValue(null);
                long total = 0;
                lock (table) foreach (var record in table.Values) total += (long)record.GetType().GetProperty("Size").GetValue(record);
                return total;
            }
            catch { return -1; }
        }

        static string NativeByFrame()
        {
            try
            {
                var type = Type.GetType("Waylith.Runtime.NativeAllocationRuntime, Waylith");
                var table = (System.Collections.IDictionary)type.GetField("Allocations", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).GetValue(null);
                var buckets = new SortedDictionary<int, (long bytes, int count)>();
                var kinds = new SortedDictionary<string, (long bytes, int count)>();
                var sizes = new SortedDictionary<int, (long bytes, int count)>();
                void Add<K>(SortedDictionary<K, (long bytes, int count)> d, K key, long size) { d.TryGetValue(key, out var b); d[key] = (b.bytes + size, b.count + 1); }
                lock (table) foreach (var record in table.Values)
                {
                    long size = (long)record.GetType().GetProperty("Size").GetValue(record);
                    Add(buckets, (int)record.GetType().GetProperty("FrameAllocated").GetValue(record) / 500 * 500, size);
                    Add(kinds, record.GetType().GetProperty("Allocator").GetValue(record).ToString(), size);
                    int log2 = 0; while ((1L << (log2 + 2)) <= size) log2 += 2;
                    Add(sizes, log2, size);
                }
                string Format<K>(SortedDictionary<K, (long bytes, int count)> d, Func<K, string> key) => string.Join(" ", d.Where(p => p.Value.bytes > 20 << 20).Select(p => string.Format(CultureInfo.InvariantCulture, "{0}:{1:F0}MB/{2}", key(p.Key), p.Value.bytes / 1048576d, p.Value.count)));
                return Format(buckets, k => k.ToString()) + " byKind=" + Format(kinds, k => k) + " bySize=" + Format(sizes, k => "2^" + k);
            }
            catch (Exception e) { return e.GetType().Name; }
        }

        /// <summary>Runs with the game paused, right before the summary saves. The game plays on while FPS and TPS are sampled.</summary>
        public static Action BeforeSave;
        public static IEnumerable<Func<bool>> Summary(string mode)
        {
            yield return () => Ready;
            // -openWorldProbeAtTick=N: run at Ultrafast until game tick N first, so modes and vanilla compare at the same game age
            // (from about tick 20,000 wild plants start dying of old age, and each death scans whole-map lists).
            if (GenCommandLine.TryGetCommandLineArg("openWorldProbeAtTick", out string atTick) && int.TryParse(atTick, out int probeTick) && Find.TickManager.TicksGame < probeTick)
            {
                Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
                yield return () => Find.TickManager.TicksGame >= probeTick;
            }
            // Same view in every host: map centre at a fixed zoom, then let the camera and meshes settle.
            Find.CameraDriver.SetRootPosAndSize(Find.CurrentMap.Center.ToVector3Shifted(), CameraZoom);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
            var settle = Stopwatch.StartNew();
            yield return () => settle.Elapsed.TotalSeconds >= 2;
            frames = 0;
            worstFrameMs = 0;
            sampleFrames = true;
            TestLog.Trace("[OWTEST] perf frames start"); // profiler hook for the 1x frame phase
            var timer = Stopwatch.StartNew();
            yield return () => timer.Elapsed.TotalSeconds >= 10;
            sampleFrames = false;
            double fps = frames / timer.Elapsed.TotalSeconds;
            double worst = worstFrameMs;

            Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
            TestLog.Trace("[OWTEST] perf ultrafast start"); // profiler hook: Tools/profile.ps1 attaches here
            int ticks = Find.TickManager.TicksGame;
            timer.Restart();
            yield return () => timer.Elapsed.TotalSeconds >= 10;
            double tps = (Find.TickManager.TicksGame - ticks) / timer.Elapsed.TotalSeconds;
            double msPerTick = Find.TickManager.MeanTickTime;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            // An autosave queued by the last tick would run after LoadGame below has disposed the game, and hang or fail.
            yield return () => !LongEventHandler.AnyEventNowOrWaiting;
            double gcMB = GC.GetTotalMemory(true) / 1048576d;
            double privateMB, workingSetMB;
            using (var process = Process.GetCurrentProcess())
            {
                privateMB = process.PrivateMemorySize64 / 1048576d;
                workingSetMB = process.WorkingSet64 / 1048576d;
            }

            var gcInfo = GC.GetGCMemoryInfo(GCKind.Any);
            TestLog.Trace(string.Format(CultureInfo.InvariantCulture, "[OWTEST] perf nativeTracked MB={0:F1} frame={1} byFrame={2}", TrackedNativeBytes() / 1048576d, Time.frameCount, NativeByFrame()));
            TestLog.Trace(string.Format(CultureInfo.InvariantCulture, "[OWTEST] perf memory gcMB={0:F1} privateMB={1:F1} gcCommittedMB={2:F1} gcFragmentedMB={3:F1} gcHeapMB={4:F1}",
                gcMB, privateMB, gcInfo.TotalCommittedBytes / 1048576d, gcInfo.FragmentedBytes / 1048576d, gcInfo.HeapSizeBytes / 1048576d));
            string save = "OpenWorld_perf_" + mode;
            BeforeSave?.Invoke();
            timer.Restart();
            GameDataSaveLoader.SaveGame(save);
            double saveS = timer.Elapsed.TotalSeconds;
            double saveMB = new FileInfo(GenFilePaths.FilePathForSavedGame(save)).Length / 1048576d;
            var oldGame = Current.Game;
            timer.Restart();
            GameDataSaveLoader.LoadGame(save);
            yield return () => Current.Game != oldGame && Ready;
            double loadS = timer.Elapsed.TotalSeconds;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var map = Find.CurrentMap;
            foreach (var pair in hitches.OrderBy(p => p.Key))
                TestLog.Trace(string.Format(CultureInfo.InvariantCulture, "[OWTEST] perf hitch op={0} frames={1} worstFrameMs={2:F2}", pair.Key, pair.Value.Frames, pair.Value.Worst));
            var hitch = hitches.OrderByDescending(p => p.Value.Worst).FirstOrDefault();
            TestLog.Trace(string.Format(CultureInfo.InvariantCulture,
                "[OWTEST] perf summary mode={0} biome={1} seed={2} size={3} maps={4} things={5} fps={6:F1} worstFrameMs={7:F2} runWorstFrameMs={8:F2} tps={9:F1} msPerTick={10:F2} gcMB={11:F1} privateMB={12:F1} workingSetMB={13:F1} saveMB={14:F2} saveS={15:F2} loadS={16:F2} hitchWorstFrameMs={17:F2} hitchOp={18} ticks={19}",
                mode, Find.WorldGrid[Find.GameInfo.startingTile].PrimaryBiome.defName, Find.World.info.seedString, map.Size.x, Find.Maps.Count,
                Find.Maps.Sum(m => m.listerThings.AllThings.Count), fps, worst, RunWorstFrameMs,
                tps, msPerTick, gcMB, privateMB, workingSetMB, saveMB, saveS, loadS, hitch.Value?.Worst ?? 0, hitch.Key ?? "none", Find.TickManager.TicksGame));
        }
    }
}
