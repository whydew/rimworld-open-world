using System;
using System.Runtime;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    /// <summary>
    /// Proactive non-blocking Gen2 triggers when machine memory load nears 82% of threshold,
    /// and restores Interactive GC latency if load exceeds 88% so Gen2 cannot starve.
    /// </summary>
    public static class GcTuning
    {
        public static bool Enabled = true;
        public static bool UseThresholdGuard = true;

        const double ProactiveRatio = 0.82;
        const double LatencyRestoreRatio = 0.88;
        const int CheckFrameInterval = 30;
        const int CollectCooldownFrames = 600;

        static int lastCheckFrame = -1;
        static int lastCollectFrame = -1000;

        public static void Reset()
        {
            lastCheckFrame = -1;
            lastCollectFrame = -1000;
        }

        internal static void Step(bool idle)
        {
            if (!Enabled) return;
            int frame = Time.frameCount;
            if (frame - lastCheckFrame < CheckFrameInterval) return;
            lastCheckFrame = frame;

            var info = GC.GetGCMemoryInfo();
            double threshold = info.HighMemoryLoadThresholdBytes;
            if (threshold <= 0) return;
            double loadRatio = info.MemoryLoadBytes / threshold;

            if (UseThresholdGuard && loadRatio >= LatencyRestoreRatio && GCSettings.LatencyMode != GCLatencyMode.Interactive)
                GCSettings.LatencyMode = GCLatencyMode.Interactive;

            if (idle && loadRatio >= ProactiveRatio && frame - lastCollectFrame >= CollectCooldownFrames)
            {
                lastCollectFrame = frame;
                GC.Collect(2, GCCollectionMode.Forced, blocking: false);
            }
        }
    }
}
