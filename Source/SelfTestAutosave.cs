using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        static IEnumerable<string> FrozenHashes() => ChunkStore.Current.FrozenTiles
            .OrderBy(t => t.X).ThenBy(t => t.Z)
            .Select(t => $"{t.X},{t.Z}:{Convert.ToHexString(SHA256.HashData(t.Jpg))}");

        public static IEnumerable<Func<bool>> Autosave()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            var previous = Current.Game;
            GameDataSaveLoader.LoadGame("OpenWorldFixture");
            yield return () => Current.Game != previous && Perf.PerfProbe.Ready;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            if (!SelfTest.Check(!Current.Game.Info.permadeathMode && ChunkStore.Current.Snapshots.Count > 0 &&
                ChunkStore.Current.FrozenTiles.Count > 0, "autosave: non-permadeath fixture with stored chunks and images")) yield break;
            yield return Frames(5);
            TravelInvariant("before", "autosave");
            var stored = StoreHashes();
            var images = FrozenHashes().ToList();
            var windows = Windows.All.Count;
            int tick = Find.TickManager.TicksGame;
            var timer = new Stopwatch();
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            var pause = GC.GetTotalPauseDuration();
            timer.Start();
            Find.Autosaver.DoAutosave();
            timer.Stop();
            bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
            pause = GC.GetTotalPauseDuration() - pause;
            const string name = "Autosave-1";
            var file = new FileInfo(GenFilePaths.FilePathForSavedGame(name));
            if (!SelfTest.Check(file.Exists && file.Length > 0, "autosave: first rotation file written")) yield break;
            SelfTest.Info(FormattableString.Invariant($"perf autosave tick={tick} windows={windows} stored={stored.Count} frozen={images.Count} wallMs={timer.Elapsed.TotalMilliseconds:F1} threadMB={bytes / 1048576d:F1} gcMs={pause.TotalMilliseconds:F1} fileMB={file.Length / 1048576d:F2}"));
            previous = Current.Game;
            GameDataSaveLoader.LoadGame(name);
            yield return () => Current.Game != previous && Perf.PerfProbe.Ready;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(ChunkStore.Current.SaveVersion == ChunkStore.CurrentSaveVersion, "autosave: migrated save format survives reload");
            SelfTest.Check(Windows.All.Count == windows && Find.TickManager.TicksGame == tick, "autosave: windows and tick restored");
            SelfTest.Check(stored.SequenceEqual(StoreHashes()), "autosave: snapshot contents restored");
            SelfTest.Check(images.SequenceEqual(FrozenHashes()), "autosave: every frozen JPEG restored byte for byte");
            TravelInvariant("reloaded", "autosave");
        }
    }
}
