using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using RimWorld;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        // One quadrum (15 days of 60,000 ticks) in six cycles. Each cycle walks the group, splits off a colonist and merges
        // it back, runs a raid, plays the rest of the cycle with the storyteller on, then saves, reloads and compares.
        const int SoakCycleTicks = 150000, SoakSlice = 30000;
        const string SoakSave = "OpenWorld_soak_selftest";

        static List<Pawn> SoakColonists() => Windows.All.SelectMany(w => w.Group).Where(p => p.IsColonistPlayerControlled).ToList();

        // Ultrafast until done or the real-time cap; keeps colonists fed and calm and closes pausing dialogs.
        static Func<bool> SoakUntil(Func<bool> done, double seconds = 600)
        {
            var timer = Stopwatch.StartNew();
            return Until(() =>
            {
                KeepAlive(Windows.All.SelectMany(w => w.Group).Where(p => p.IsColonist).ToList()); // mental states too
                foreach (var dialog in Find.WindowStack.Windows.Where(d => d.forcePause).ToList()) dialog.Close(false);
                if (done()) return true;
                if (timer.Elapsed.TotalSeconds < seconds) return false;
                SelfTest.Check(false, $"soak: wait gave up after {seconds:F0} s at tick {Find.TickManager.TicksGame}");
                return true;
            });
        }

        // Reproduce a roaming tamed animal reaching the edge during the year run.
        public static IEnumerable<Func<bool>> ExitReplay()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            var previous = Current.Game;
            GameDataSaveLoader.LoadGame("OpenWorldFixture");
            yield return () => Current.Game != previous && Perf.PerfProbe.Ready;
            previous = null;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var animals = Windows.All.SelectMany(Windows.Travellers).Where(p => p.def.defName == "Alpaca").ToList();
            if (!SelfTest.Check(animals.Count > 0, "exit replay: player alpaca loaded")) yield break;
            int target = Find.TickManager.TicksGame + 30000;
            var exit = new Verse.AI.JobGiver_ExitMapBest();
            foreach (var animal in animals)
                SelfTest.Check(exit.TryIssueJobPackage(animal, default).Job == null,
                    $"exit replay: {animal.ThingID} refuses the map exit job");
            yield return SoakUntil(() => Find.TickManager.TicksGame >= target && !Loading.Busy);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(animals.All(p => p.Spawned && p.Faction == Faction.OfPlayer && p.CurJob?.exitMapOnArrival != true),
                $"exit replay: player animals remain in their windows at tick {Find.TickManager.TicksGame}");
            TravelInvariant("after exit replay", "exit replay");
        }

        public static IEnumerable<Func<bool>> Soak(int cycles = 6, bool splitOnly = false)
        {
            foreach (var wait in WaitForGame()) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            // Closing a naming dialog without accepting leaves it eligible every tick.
            // Use the vanilla completion path in this isolated test colony only.
            if (!Faction.OfPlayer.HasName) NamePlayerFactionDialogUtility.Named("Open World Testers");
            foreach (var settlement in Find.WorldObjects.Settlements.Where(s => s.Faction == Faction.OfPlayer && !s.namedByPlayer))
                NamePlayerSettlementDialogUtility.Named(settlement, $"Test colony {settlement.ID}");
            DebugSettings.enablePlayerDamage = false; // raids and storyteller threats must not end the run
            DebugSettings.enableRandomMentalStates = false;
            // Storyteller diseases kill without damage (a plague killed a colonist in a trial run); reuse the expedition guard.
            new HarmonyLib.Harmony("matt.openworld.soak").Patch(HarmonyLib.AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.Kill)),
                prefix: new HarmonyLib.HarmonyMethod(typeof(SelfTestScripts), nameof(ProtectColonists)));
            Windows.AutoSplit = Windows.AutoMerge = true;
            int start = Find.TickManager.TicksGame;
            var wall = Stopwatch.StartNew();
            for (int cycle = 1; cycle <= cycles; cycle++)
            {
                // Verse stops forwarding messages at 10,000 per session. Keep
                // each cycle below that cap without clearing the log or counters.
                Log.ResetMessageCount();
                string name = $"soak: cycle {cycle}";
                // Colonists wander off into their own windows in normal play; walk them back to one group first.
                var home = Windows.All.Where(x => x.Group.Any(p => p.IsColonistPlayerControlled)).OrderByDescending(x => x.Group.Count(p => p.IsColonistPlayerControlled)).First();
                var gather = home.GlobalCell(home.Group.First(p => p.IsColonistPlayerControlled).Position);
                foreach (var x in Windows.All.Where(x => x != home).ToList())
                    foreach (var p in x.Group.Where(p => p.IsColonistPlayerControlled)) x.SetWalkOrder(p, gather, false);
                yield return SoakUntil(() => !Loading.Busy && SoakColonists().Select(p => p.Map).Distinct().Count() == 1);
                SelfTest.Info($"{name} colonists in {SoakColonists().Select(p => p.Map).Distinct().Count()} window(s) after regrouping");
                var w = Windows.All.OrderByDescending(x => x.Group.Count(p => p.IsColonistPlayerControlled)).First();
                Current.Game.CurrentMap = w.map;
                var group = w.Group.Where(p => p.IsColonistPlayerControlled).ToList();
                if (!SelfTest.Check(group.Count >= 2, $"{name} home window has {group.Count} colonists")) yield break;

                // The whole group walks three chunks east; the window recentres behind it.
                int recycles = w.Recycles;
                w.AutoMove = true; w.WalkGroup(1, 0, 3, group);
                yield return SoakUntil(() => !Loading.Busy && !w.Walking);
                SelfTest.Check(!w.Walking && w.Recycles > recycles, $"{name} group walked east, window recycled {w.Recycles - recycles} times");

                // One colonist walks past the link distance (split), then walks back (merge).
                // The others stay drafted in place; at work they can follow the walker (a trial run never split).
                // The group may finish several chunks apart. Measure east from the
                // easternmost teammate so nobody can link the scout back to the group.
                var b = group.Last(); int far = Windows.LinkDistance + 2;
                foreach (var p in group.Where(p => p != b)) { p.drafter.Drafted = true; p.pather.StopDead(); }
                var rally = group.Where(p => p != b).Select(p => w.GlobalCell(p.Position)).OrderByDescending(c => c.x).First();
                w.SetWalkOrder(b, rally + new IntVec3(far * GlobalGrid.ChunkSize, 0, 0), false);
                // Recycles keep the manager busy while the window follows, so the split can land just after arrival:
                // give it 120 settled ticks (the manager checks every 30).
                int settled = -1;
                yield return SoakUntil(() =>
                {
                    if (b.Map != w.map) return !Loading.Busy && b.Map?.GetComponent<Window>()?.Walking == false;
                    if (Loading.Busy || w.Walking) { settled = -1; return false; }
                    if (settled < 0) settled = Find.TickManager.TicksGame;
                    return Find.TickManager.TicksGame - settled >= 120;
                });
                if (b.Map == w.map) // which anchor kept the walker linked (pets and loaders anchor too)
                    SelfTest.Info($"{name} no split; anchors chunk/cell distance to walker: " + string.Join(", ", Windows.Anchors(w).Where(t => t != b)
                        .Select(t => $"{t.LabelShort}={Windows.Distance(Windows.Chunk(w, t), Windows.Chunk(w, b))}/{w.GlobalCell(t.Position).DistanceTo(w.GlobalCell(b.Position)):F0}")));
                if (SelfTest.Check(b.Map != null && b.Map != w.map, $"{name} colonist walking {far} chunks away split into its own window"))
                {
                    b.Map.GetComponent<Window>().SetWalkOrder(b, rally, false);
                    yield return SoakUntil(() => !Loading.Busy && b.Map == w.map);
                    // The merge hands the walk order back; finish it so the group is together for the raid's distance checks.
                    yield return SoakUntil(() => !Loading.Busy && !w.Walking);
                    SelfTest.Check(b.Map == w.map && Windows.All.All(x => x == w || !x.Group.Contains(b)), $"{name} colonist walked back and merged into the home window");
                }
                if (splitOnly) yield break;
                // Hold the colonists drafted through the raid, as a player would, so their work doesn't walk the window away
                // from the raiders while Raid() measures the approach.
                foreach (var p in SoakColonists()) { w.CancelWalk(p); p.drafter.Drafted = true; p.pather.StopDead(); }
                // Raid() waits on raw ticks; a storyteller threat letter auto-pauses (MajorThreat) and would stall it.
                foreach (var wait in Raid(anyTarget: true)) yield return SoakUntil(wait);
                foreach (var p in SoakColonists()) p.drafter.Drafted = false;

                // Play out the rest of the cycle; vanilla autosaves fire on their own here.
                int target = start + cycle * SoakCycleTicks, ticks = Find.TickManager.TicksGame;
                var played = Stopwatch.StartNew();
                while (Find.TickManager.TicksGame < target)
                {
                    int slice = Math.Min(target, Find.TickManager.TicksGame + SoakSlice);
                    yield return SoakUntil(() => Find.TickManager.TicksGame >= slice && !Loading.Busy, 1800);
                    if (Find.TickManager.TicksGame < slice) yield break;
                    Log.ResetMessageCount();
                }
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                double tps = (Find.TickManager.TicksGame - ticks) / played.Elapsed.TotalSeconds;
                yield return () => !Loading.Busy;

                // Save, reload and compare everything a player would notice losing.
                TravelInvariant($"cycle {cycle} before save", "soak");
                var ownership = Windows.All.Select(x => x.DumpOwnership()).ToList();
                var loadedLines = Windows.All.Select(_ => new List<List<string>>()).ToList();
                var loaded = Windows.All.Select((x, m) => LoadedHashes(x.map, loadedLines[m])).ToList();
                var stored = StoreHashes(); int tick = Find.TickManager.TicksGame;
                var game = Current.Game; var timer = Stopwatch.StartNew();
                GameDataSaveLoader.SaveGame(SoakSave);
                double saveS = timer.Elapsed.TotalSeconds;
                double saveMB = new System.IO.FileInfo(GenFilePaths.FilePathForSavedGame(SoakSave)).Length / 1048576d;
                timer.Restart();
                GameDataSaveLoader.LoadGame(SoakSave);
                yield return () => Current.Game != game && Perf.PerfProbe.Ready && Find.CurrentMap.GetComponent<Window>()?.Initialized == true;
                double loadS = timer.Elapsed.TotalSeconds;
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                SelfTest.Check(Find.TickManager.TicksGame == tick && ownership.SequenceEqual(Windows.All.Select(x => x.DumpOwnership())),
                    $"{name} tick, windows and ownership survive save/load");
                var reloadedLines = Windows.All.Select(_ => new List<List<string>>()).ToList();
                var reloaded = Windows.All.Select((x, m) => LoadedHashes(x.map, reloadedLines[m])).ToList();
                for (int m = 0; m < Math.Min(loaded.Count, reloaded.Count); m++)
                    for (int i = 0; i < Math.Min(loaded[m].Count, reloaded[m].Count); i++)
                        if (loaded[m][i] != reloaded[m][i])
                        {
                            SelfTest.Info($"{name} map {Windows.All[m].map.uniqueID} slot {i} hash changed on save/load");
                            DiffLines(loadedLines[m][i], reloadedLines[m][i]);
                        }
                SelfTest.Check(loaded.SelectMany(h => h).SequenceEqual(reloaded.SelectMany(h => h)) && stored.SequenceEqual(StoreHashes()),
                    $"{name} all {loaded.Sum(h => h.Count)} loaded and {stored.Count} stored chunk hashes survive save/load");
                TravelInvariant($"cycle {cycle} loaded", "soak");
                // Iterator locals outlive the cycle: drop the old game's maps and the line copies before measuring memory.
                loadedLines = reloadedLines = null; game = null; w = home = null; group = null; b = null;
                double gcMB = GC.GetTotalMemory(true) / 1048576d, privateMB;
                using (var process = Process.GetCurrentProcess()) privateMB = process.PrivateMemorySize64 / 1048576d;
                SelfTest.Info(string.Format(CultureInfo.InvariantCulture,
                    "perf soak cycle={0} tick={1} wallMin={2:F1} tps={3:F1} windows={4} maps={5} colonists={6} snapshots={7} frozen={8} gcMB={9:F0} privateMB={10:F0} saveMB={11:F1} saveS={12:F2} loadS={13:F2}",
                    cycle, tick, wall.Elapsed.TotalMinutes, tps, Windows.All.Count, Find.Maps.Count, SoakColonists().Count,
                    ChunkStore.Current.Snapshots.Count, ChunkStore.Current.FrozenTiles.Count, gcMB, privateMB, saveMB, saveS, loadS));
            }
            SelfTest.Check(Find.TickManager.TicksGame - start >= cycles * SoakCycleTicks, $"soak: played {Find.TickManager.TicksGame - start} ticks over {cycles} cycles in {wall.Elapsed.TotalMinutes:F1} min");
        }
    }
}
