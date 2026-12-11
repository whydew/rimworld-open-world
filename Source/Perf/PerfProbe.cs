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
        public static bool Ready => Current.ProgramState == ProgramState.Playing &&
            Find.CurrentMap != null && !LongEventHandler.AnyEventNowOrWaiting;

        public static void OnFrame()
        {
            double now = clock.Elapsed.TotalMilliseconds;
            bool playing = Current.ProgramState == ProgramState.Playing && !LongEventHandler.AnyEventNowOrWaiting;
            if (playing && previousPlaying && Time.frameCount == lastFrame + 1)
            {
                double delta = now - lastFrameMs;
                RunWorstFrameMs = Math.Max(RunWorstFrameMs, delta);
                if (sampleFrames)
                {
                    frames++;
                    worstFrameMs = Math.Max(worstFrameMs, delta);
                }
            }
            lastFrameMs = now;
            lastFrame = Time.frameCount;
            previousPlaying = playing;
        }

        public static IEnumerable<Func<bool>> Summary(string mode)
        {
            yield return () => Ready;
            // Same view in every host: map centre at a fixed zoom, then let the camera and meshes settle.
            Find.CameraDriver.SetRootPosAndSize(Find.CurrentMap.Center.ToVector3Shifted(), CameraZoom);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
            var settle = Stopwatch.StartNew();
            yield return () => settle.Elapsed.TotalSeconds >= 2;
            frames = 0;
            worstFrameMs = 0;
            sampleFrames = true;
            var timer = Stopwatch.StartNew();
            yield return () => timer.Elapsed.TotalSeconds >= 10;
            sampleFrames = false;
            double fps = frames / timer.Elapsed.TotalSeconds;
            double worst = worstFrameMs;

            Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
            int ticks = Find.TickManager.TicksGame;
            timer.Restart();
            yield return () => timer.Elapsed.TotalSeconds >= 10;
            double tps = (Find.TickManager.TicksGame - ticks) / timer.Elapsed.TotalSeconds;
            double msPerTick = Find.TickManager.MeanTickTime;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            double gcMB = GC.GetTotalMemory(true) / 1048576d;
            double privateMB, workingSetMB;
            using (var process = Process.GetCurrentProcess())
            {
                privateMB = process.PrivateMemorySize64 / 1048576d;
                workingSetMB = process.WorkingSet64 / 1048576d;
            }

            string save = "OpenWorld_perf_" + mode;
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
            Log.Message(string.Format(CultureInfo.InvariantCulture,
                "[OWTEST] perf summary mode={0} biome={1} seed={2} size={3} maps={4} things={5} fps={6:F1} worstFrameMs={7:F2} runWorstFrameMs={8:F2} tps={9:F1} msPerTick={10:F2} gcMB={11:F1} privateMB={12:F1} workingSetMB={13:F1} saveMB={14:F2} saveS={15:F2} loadS={16:F2}",
                mode, map.Biome.defName, Find.World.info.seedString, map.Size.x, Find.Maps.Count,
                Find.Maps.Sum(m => m.listerThings.AllThings.Count), fps, worst, RunWorstFrameMs,
                tps, msPerTick, gcMB, privateMB, workingSetMB, saveMB, saveS, loadS));
        }
    }
}
