using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        static void WindowsInvariant(string step)
        {
            string errors = Windows.CheckOwnership();
            SelfTest.Check(errors.Length == 0, "windows: " + step + " invariant " + (errors.Length == 0 ? "OK" : errors));
        }
        // Fog, snow, wandering wildlife and filth change while two maps tick; compare the fixture chunk's ground and its other things.
        static List<string> MarkedLines(Map map, IntVec3 steel)
        {
            var s = ChunkSnapshot.Capture(map, new CellRect(steel.x / 50 * 50, steel.z / 50 * 50, 50, 50).Cells, metadata: false);
            var values = new int[s.Cells.Count * 8]; DataSerializeUtility.LoadInt(s.Grids, values.Length, (i, v) => values[i] = v);
            for (int i = 0; i < s.Cells.Count; i++) { values[i * 8 + 6] = 0; values[i * 8 + 7] = 0; }
            s.Grids = DataSerializeUtility.SerializeInt(values); s.Things.RemoveAll(t => t is Pawn || t is Filth);
            return s.ContentLines();
        }
        static void DiffLines(List<string> before, List<string> after)
        {
            var cells = before.Except(after).Where(l => l.StartsWith("cell ")).Select(l => IntVec3.FromString(l.Substring(5, l.IndexOf(')') - 4))).ToList();
            if (cells.Count > 0) SelfTest.Info($"  {cells.Count} cells differ, x {cells.Min(c => c.x)}..{cells.Max(c => c.x)} z {cells.Min(c => c.z)}..{cells.Max(c => c.z)}");
            foreach (var line in before.Except(after).Take(10)) SelfTest.Info("  before only: " + line);
            foreach (var line in after.Except(before).Take(10)) SelfTest.Info("  after only: " + line);
        }
        static bool SameMarked(List<string> before, Map map, IntVec3 steel)
        {
            var after = MarkedLines(map, steel); if (before.SequenceEqual(after)) return true;
            DiffLines(before, after); return false;
        }
        static Func<bool> WindowTicks(int count)
        {
            int target = Find.TickManager.TicksGame + count;
            return Until(() =>
            {
                KeepAlive(Windows.All.SelectMany(w => w.Group).ToList());
                // A recycle can finish at the tick target; the manager still needs its next 30-tick pass.
                if (Loading.Busy) { target = Math.Max(target, Find.TickManager.TicksGame + 31); return false; }
                return Find.TickManager.TicksGame >= target;
            });
        }
        static void WindowTeleport(Pawn pawn, IntVec3 chunk)
        {
            var w = pawn.Map.GetComponent<Window>(); var c = w.SlotRect(chunk.x, chunk.z).CenterCell;
            if (!w.Owns(chunk.x, chunk.z)) throw new InvalidOperationException("Window teleport fixture requires an owned chunk: " + chunk);
            ClearFixture(pawn.Map, CellRect.CenteredOn(c, 12));
            pawn.Map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); Teleport(pawn, c);
            foreach (var p in w.Group) FloodFillerFog.FloodUnfog(p.Position, pawn.Map); // later fixture clears may refog earlier teleports
        }
        static void QueuedSlotEntry(Window w, Pawn pawn)
        {
            var enter = AccessTools.Method(typeof(Pawn_PathFollower), "TryEnterNextPathCell");
            bool Owned(IntVec3 c) => w.Owned.Count == 0 || w.Owned[c.z / 50 * w.Slots + c.x / 50];
            var border = Windows.Addresses(w).Where(c => !w.Owns(c.x, c.z))
                .SelectMany(c => w.SlotRect(c.x, c.z).EdgeCells)
                .SelectMany(to => GenAdj.CardinalDirections.Select(d => (from: Cylinder.Wrap(to + d), to)))
                .Where(p => Owned(p.from) && p.from.Standable(w.map) && p.to.GetEdifice(w.map) == null).Take(1).ToList();
            if (!SelfTest.Check(border.Count == 1, "windows: queued entry fixture has an owned/foreign border")) return;
            var original = pawn.Position;
            void CheckEntry(IntVec3 from, IntVec3 to, string state)
            {
                Teleport(pawn, from);
                // Model a move already queued before unloading, at the actual vanilla entry seam.
                // No path calculation follows: blocked entry must discard this cached nextCell first.
                pawn.pather.nextCell = to;
                string error = "";
                try { enter.Invoke(pawn.pather, null); }
                catch (System.Reflection.TargetInvocationException e) { error = " threw " + e.InnerException?.GetType().Name; }
                SelfTest.Check(error.Length == 0 && pawn.Position == from && pawn.pather.nextCell == from,
                    "windows: queued movement cannot enter " + state + " slot" + error);
            }
            try
            {
                CheckEntry(border[0].from, border[0].to, "foreign void");
                var target = GenAdj.CardinalDirections.Select(d => Cylinder.Wrap(original + d))
                    .Where(c => Owned(c) && c.Standable(w.map) && c.GetEdifice(w.map) == null).Take(1).ToList();
                if (!SelfTest.Check(target.Count == 1, "windows: queued entry fixture has an owned pending target")) return;
                int slot = target[0].z / 50 * w.Slots + target[0].x / 50;
                bool added = w.Pending.Add(slot);
                try { CheckEntry(original, target[0], "pending owned"); }
                finally { if (added) w.Pending.Remove(slot); }
            }
            finally { Teleport(pawn, original); }
        }
        // Accelerate the empty stretches of a circumnavigation with real window relocations.
        public static IEnumerable<Func<bool>> Lap()
        {
            foreach (var step in WaitForGame()) yield return step;
            CatchUp.Enabled = false;
            Windows.AutoSplit = Windows.AutoMerge = true;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var home = Find.CurrentMap.GetComponent<Window>();
            var party = home.Group.Where(p => p.IsColonistPlayerControlled).ToList();
            if (!SelfTest.Check(party.Count >= 2, "lap: two groups available")) yield break;
            var anchor = Windows.Chunk(home, party[0]);
            foreach (var p in party) WindowTeleport(p, anchor);
            var marker = ThingMaker.MakeThing(ThingDefOf.Steel);
            marker.stackCount = 37;
            GenSpawn.Spawn(marker, party[0].Position + IntVec3.East, home.map);
            int id = marker.thingIDNumber, width = GlobalGrid.Current.CircumferenceChunks;
            int gap = Windows.LinkDistance + 1;
            var scout = party.Last();
            WindowTeleport(scout, anchor + new IntVec3(gap, 0, 0));
            yield return WindowTicks(120);
            var wait = Stopwatch.StartNew();
            yield return Until(() => (Windows.All.Count == 2 && !Loading.Busy) || wait.Elapsed.TotalSeconds > 120);
            if (!SelfTest.Check(scout.Map != home.map, "lap: eastbound split")) yield break;
            Windows.AutoMerge = false;
            foreach (int dx in new[] { width / 2, width - gap, width - 1 })
            {
                var target = anchor + new IntVec3(dx, 0, 0);
                Windows.Relocate(scout.Map.GetComponent<Window>(), target);
                yield return () => !Loading.Busy;
                var actual = Windows.Chunk(scout.Map.GetComponent<Window>(), scout);
                if (!SelfTest.Check(Windows.Distance(actual, target) <= 1, $"lap: reached {dx} of {width} chunks")) yield break;
                WindowsInvariant($"lap at {dx}");
            }
            Windows.AutoMerge = true;
            yield return WindowTicks(180);
            SelfTest.Check(Windows.All.Count == 1 && party.All(p => p.Spawned && p.Map == scout.Map), "lap: reunited from the west");
            int[] ids = party.Select(p => p.thingIDNumber).ToArray();
            void Verify(string label)
            {
                WindowsInvariant(label);
                var things = Windows.All.SelectMany(w => w.map.listerThings.AllThings).ToList();
                SelfTest.Check(ids.All(n => things.Count(t => t.thingIDNumber == n) == 1) &&
                    things.Count(t => t.thingIDNumber == id) == 1 && things.Single(t => t.thingIDNumber == id).stackCount == 37,
                    "lap: unique group and intact home stack " + label);
            }
            Verify("before save");
            var game = Current.Game;
            GameDataSaveLoader.SaveGame("OpenWorld_lap_selftest");
            GameDataSaveLoader.LoadGame("OpenWorld_lap_selftest");
            yield return () => Current.Game != game && Current.ProgramState == ProgramState.Playing && Find.CurrentMap?.GetComponent<Window>().Initialized == true;
            Verify("after reload");
        }

        public static IEnumerable<Func<bool>> ManyWindows()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            CatchUp.Enabled = false; Windows.AutoSplit = Windows.AutoMerge = true;
            var old = Find.CurrentMap.GetComponent<Window>(); var group = old.Group.Where(p => p.IsColonistPlayerControlled).ToList();
            if (!SelfTest.Check(Windows.All.Count == 1 && group.Count >= 2, "windows: one window and at least two colonists")) yield break;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            // Keep the starting group inside one chunk, so exactly one colonist leaves.
            var anchor = Windows.Chunk(old, group[0]);
            foreach (var p in group) WindowTeleport(p, anchor);
            WindowsInvariant("initial");
            var b = group.Last(); int bId = b.thingIDNumber, oldId = old.map.uniqueID;
            // One chunk short of B: nearer the new window by more than the hysteresis.
            var marked = anchor + new IntVec3(Windows.LinkDistance, 0, 0); var rect = old.SlotRect(marked.x, marked.z);
            ClearFixture(old.map, rect);
            foreach (var c in rect) old.map.terrainGrid.SetTerrain(c, TerrainDefOf.Concrete);
            var steelCell = rect.CenterCell; var wallCell = steelCell + new IntVec3(2, 0, 0);
            var steel = ThingMaker.MakeThing(ThingDefOf.Steel); steel.stackCount = 37; GenSpawn.Spawn(steel, steelCell, old.map);
            GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite), wallCell, old.map);
            var zone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, old.map.zoneManager) { label = "OW windows marked" };
            old.map.zoneManager.RegisterZone(zone); zone.AddCell(steelCell); int zoneId = zone.ID;
            var modCell = steelCell + new IntVec3(0, 0, 2); var modZone = new SelfTestZone(old.map.zoneManager);
            old.map.zoneManager.RegisterZone(modZone); modZone.AddCell(modCell);
            old.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); var hash = MarkedLines(old.map, steelCell);
            SelfTest.Check(steel.Spawned && zone.ContainsCell(steelCell) && wallCell.GetEdifice(old.map) != null, "windows: marked steel, stockpile and wall placed");
            foreach (var wait in Screenshot("windows_marked", steelCell, 35)) yield return wait;
            // A render-distance change mid-game must not resize the next window: all torus windows share one size.
            int setting = Window.SettingSlots; Window.SettingSlots = setting == Window.MinRingSlots ? setting + 2 : Window.MinRingSlots;
            WindowTeleport(b, anchor + new IntVec3(Windows.LinkDistance + 1, 0, 0));
            // The split queues behind any running recycle; wait for the finished split, not a fixed tick count.
            yield return WindowTicks(90);
            var splitWait = Stopwatch.StartNew();
            yield return Until(() => { KeepAlive(Windows.All.SelectMany(w => w.Group).ToList()); return (Windows.All.Count == 2 && !Loading.Busy) || splitWait.Elapsed.TotalSeconds >= 120; });
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; Window.SettingSlots = setting;
            if (!SelfTest.Check(Windows.All.Count == 2 && b.Map != old.map && group.Where(p => p != b).All(p => p.Map == old.map), "windows: manager split B into a second map")) yield break;
            var newer = b.Map.GetComponent<Window>(); int newId = newer.map.uniqueID, parentId = newer.map.Parent.ID;
            SelfTest.Check(Windows.All.All(w => Cylinder.On(w.map)) && Find.CurrentMap == old.map, "windows: both maps are toruses and current map unchanged");
            WindowsInvariant("split");
            QueuedSlotEntry(newer, b);
            SelfTest.Check(newer.Owns(marked.x, marked.z) && SameMarked(hash, newer.map, steelCell), "windows: nearer window owns marked chunk with identical content hash");
            SelfTest.Check(newer.Slots == old.Slots, $"windows: split window kept the game's {old.Slots}-chunk size after the setting changed");
            int live = Window.CompactSplits ? Window.CompactSlots + (old.Slots - Window.CompactSlots) % 2 : old.Slots;
            SelfTest.Check(newer.LiveSlots == live && old.LiveSlots == old.Slots,
                $"windows: split has {live} live slots across and home stays full");
            SelfTest.Check(newer.map.zoneManager.AllZones.Any(z => z is SelfTestZone && z.ContainsCell(modCell)), "windows: modded zone type twin holds its cell");
            SelfTest.Check(newer.map.zoneManager.AllZones.Any(z => z.ID != zoneId && z.RenamableLabel == zone.RenamableLabel && z.ContainsCell(steelCell)), "windows: labelled stockpile twin holds the steel cell");
            int ticks = Find.TickManager.TicksGame; var perf = Stopwatch.StartNew();
            yield return Until(() => { KeepAlive(Windows.All.SelectMany(w => w.Group).ToList()); return perf.Elapsed.TotalSeconds >= (SelfTest.NoPerf ? 1 : 10); });
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Info($"perf windows=2 tps={(Find.TickManager.TicksGame - ticks) / perf.Elapsed.TotalSeconds:F1} msPerTick={Find.TickManager.MeanTickTime:F2} gcMB={GC.GetTotalMemory(false) / 1048576} privateMB={Process.GetCurrentProcess().PrivateMemorySize64 / 1048576}");
            int eastStep = Math.Min(3, (newer.LiveSlots - 1) / 2 - 1);
            for (int i = 0; i < 2; i++)
            {
                int before = newer.Recycles;
                var target = Windows.Chunk(newer, b) + new IntVec3(eastStep, 0, 0);
                if (newer.LiveSlots <= 6) target.x = newer.Center.x + 2;
                WindowTeleport(b, target);
                yield return WindowTicks(120); Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                SelfTest.Check(newer.Recycles > before, $"windows: east step {i + 1} recycled"); WindowsInvariant("east step " + (i + 1));
            }
            var pathTarget = Cylinder.Wrap(b.Position + new IntVec3(20, 0, 0));
            ClearFixture(b.Map, CellRect.CenteredOn(b.Position, 23).ClipInsideMap(b.Map)); b.Map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); FloodFillerFog.FloodUnfog(b.Position, b.Map);
            SelfTest.Check(b.CanReach(pathTarget, PathEndMode.OnCell, Danger.Deadly), "windows: B can path 20 cells after recycling");
            Current.Game.CurrentMap = newer.map;
            foreach (var wait in Screenshot("windows_two", b.Position, 70)) yield return wait;
            Current.Game.CurrentMap = old.map;
            var ownership = Windows.All.Select(w => w.DumpOwnership()).ToList();
            var loaded = Windows.All.Select(w => LoadedHashes(w.map)).ToList(); var stored = StoreHashes();
            var loadedLines = Windows.All.Select(w => Windows.Addresses(w).Select(c => ChunkSnapshot.Capture(w.map, w.SlotRect(c.x, c.z).Cells).ContentLines()).ToList()).ToList();
            foreach (var w in Windows.All) SelfTest.Info($"windows: before save map {w.map.uniqueID} pawns " + string.Join(" ", w.map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == Faction.OfPlayer).Select(p => $"{p.LabelShort}@{p.Position}")));
            var game = Current.Game; GameDataSaveLoader.SaveGame("OpenWorld_windows_selftest"); GameDataSaveLoader.LoadGame("OpenWorld_windows_selftest");
            yield return () => Current.Game != game && Current.ProgramState == ProgramState.Playing && Find.CurrentMap?.GetComponent<Window>().Initialized == true;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            if (!SelfTest.Check(Windows.All.Count == 2, "windows: loaded exactly two windows")) yield break;
            old = Windows.All.First(w => w.map.uniqueID == oldId); newer = Windows.All.First(w => w.map.uniqueID == newId); b = newer.Group.First(p => p.thingIDNumber == bId);
            SelfTest.Check(newer.LiveSlots == live && newer.Owned.Count(o => o) <= live * live,
                "windows: live area survives save/load");
            group = old.Group.Concat(newer.Group).Where(p => p.IsColonistPlayerControlled).ToList();
            SelfTest.Check(Windows.All.Count == 2 && ownership.SequenceEqual(Windows.All.Select(w => w.DumpOwnership())), "windows: two windows and ownership dumps survive save/load");
            var reloaded = Windows.All.Select(w => LoadedHashes(w.map)).ToList(); var restoredStore = StoreHashes();
            for (int m = 0; m < reloaded.Count; m++)
                for (int i = 0; i < reloaded[m].Count; i++)
                {
                    if (loaded[m][i] != reloaded[m][i]) SelfTest.Info($"windows: map {Windows.All[m].map.uniqueID} slot ({i % Windows.All[m].Slots},{i / Windows.All[m].Slots}) owned={Windows.All[m].Owned[i]} hash changed on save/load");
                    if (loaded[m][i] != reloaded[m][i]) DiffLines(loadedLines[m][i], ChunkSnapshot.Capture(Windows.All[m].map, new CellRect(i % Windows.All[m].Slots * 50, i / Windows.All[m].Slots * 50, 50, 50).Cells).ContentLines());
                }
            foreach (var line in stored.Except(restoredStore)) SelfTest.Info("windows: stored before save only " + line);
            foreach (var line in restoredStore.Except(stored)) SelfTest.Info("windows: stored after load only " + line);
            SelfTest.Check(loaded.SelectMany(h => h).SequenceEqual(reloaded.SelectMany(h => h)) && stored.SequenceEqual(restoredStore), "windows: every loaded and stored snapshot hash survives save/load");
            WindowsInvariant("loaded"); Current.Game.CurrentMap = newer.map;
            int guard = 0;
            while (Windows.All.Count > 1 && guard++ < 20)
            {
                var at = Windows.Chunk(newer, b); at.z = anchor.z + 1; int distance = at.x - anchor.x; int step = distance <= 4 ? 1 : 2;
                if (Windows.Distance(Windows.Chunk(newer, b), anchor) <= Windows.MergeDistance) break;
                var next = at + new IntVec3(-step, 0, 0);
                // Stop on the live edge and let the window recycle before crossing it.
                next.x = Math.Max(next.x, newer.LiveX);
                // A fixture must acquire the real chunk before clearing it. Clearing foreign terrain
                // made a 25x25 Soil island at local (13,13), and put B outside ownership during merges.
                if (!newer.Owns(next.x, next.z))
                {
                    var owner = Windows.All.First(w => w.Owns(next.x, next.z));
                    Handover.Enqueue(owner, newer, new List<IntVec3> { next });
                    yield return () => !Loading.Busy;
                }
                WindowTeleport(b, next);
                yield return WindowTicks(90); Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; WindowsInvariant("return " + guard);
            }
            var mergeWait = Stopwatch.StartNew();
            yield return Until(() => (Windows.All.Count == 1 && !Loading.Busy) || mergeWait.Elapsed.TotalSeconds >= 120);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(Windows.All.Count == 1 && old.Group.Count == group.Count && Find.CurrentMap == old.map, "windows: manager merged all colonists into oldest map");
            SelfTest.Check(old.Owns(marked.x, marked.z) && SameMarked(hash, old.map, steelCell), "windows: marked chunk returned with identical content hash");
            SelfTest.Check(old.map.zoneManager.AllZones.Any(z => z.ID == zoneId && z.ContainsCell(steelCell)), "windows: steel rejoins ORIGINAL stockpile zone");
            SelfTest.Check(Windows.Addresses(old).Where(c => old.Owns(c.x, c.z)).SelectMany(c => old.SlotRect(c.x, c.z).Cells).Where(c => c.Walkable(old.map)).All(c => c.GetRegion(old.map) != null), "windows: regions valid in every owned slot");
            SelfTest.Check(!Find.WorldObjects.AllWorldObjects.Any(o => o.ID == parentId), "windows: absorbed world object removed");
            WindowsInvariant("merged"); foreach (var wait in Screenshot("windows_merged", b.Position, 70)) yield return wait;

            // Snap-merge by distance when neither group is inside the other's current interior (cross-border).
            var snapCenter = old.Center;
            foreach (var p in group) { WindowTeleport(p, snapCenter); p.pather.StopDead(); p.jobs.StopAll(); }
            var loaderDef = DefDatabase<ThingDef>.GetNamed("OpenWorld_ChunkLoader");
            var snapLoader = ThingMaker.MakeThing(loaderDef); snapLoader.SetFaction(Faction.OfPlayer);
            int west = 1, east = old.Slots <= 8 ? 0 : 1;
            var westChunk = snapCenter + new IntVec3(-west, 0, 0);
            var eastChunk = snapCenter + new IntVec3(east, 0, 0);
            var approachChunk = snapCenter + new IntVec3(east + Windows.LinkDistance, 0, 0);
            var splitChunk = snapCenter + new IntVec3(east + Windows.LinkDistance + 1, 0, 0);
            var westCell = old.SlotRect(westChunk.x, westChunk.z).CenterCell;
            ClearFixture(old.map, CellRect.CenteredOn(westCell, 3));
            GenSpawn.Spawn(snapLoader, westCell, old.map);
            old.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            foreach (var p in group.Where(p => p != b)) { WindowTeleport(p, eastChunk); p.pather.StopDead(); p.jobs.StopAll(); }
            WindowTeleport(b, splitChunk); b.pather.StopDead(); b.jobs.StopAll();
            var snapSplitWait = Stopwatch.StartNew();
            yield return Until(() => { KeepAlive(Windows.All.SelectMany(w => w.Group).ToList()); return (Windows.All.Count == 2 && !Loading.Busy) || snapSplitWait.Elapsed.TotalSeconds >= 120; });
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            if (SelfTest.Check(Windows.All.Count == 2 && b.Map != old.map, "windows: cross-border snap setup split B"))
            {
                var bWin = b.Map.GetComponent<Window>();
                if (!bWin.Owns(approachChunk.x, approachChunk.z))
                {
                    var owner = Windows.All.FirstOrDefault(w => w.Owns(approachChunk.x, approachChunk.z));
                    if (owner != null) { Handover.Enqueue(owner, bWin, new List<IntVec3> { approachChunk }); yield return () => !Loading.Busy; }
                    else { Loading.Enqueue("fill", bWin, Windows.FillSlot(bWin, approachChunk)); yield return () => !Loading.Busy; }
                }
                WindowTeleport(b, approachChunk); b.pather.StopDead(); b.jobs.StopAll();
                var snapMergeWait = Stopwatch.StartNew();
                yield return Until(() => { KeepAlive(Windows.All.SelectMany(w => w.Group).ToList()); return (Windows.All.Count == 1 && !Loading.Busy) || snapMergeWait.Elapsed.TotalSeconds >= 120; });
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                SelfTest.Check(Windows.All.Count == 1 && old.Group.Count == group.Count, "windows: cross-border groups snapped together at LinkDistance without border alignment");
                WindowsInvariant("cross-border snapped");
            }
            if (snapLoader.Spawned) snapLoader.Destroy(DestroyMode.Vanish);

            // Border-cell merge: B right up against the outer border of A's LinkDistance chunk (within SplitCellHysteresis).
            var borderHome = old.Center;
            foreach (var p in group) { WindowTeleport(p, borderHome); p.pather.StopDead(); p.jobs.StopAll(); }
            var borderSplitChunk = borderHome + new IntVec3(Windows.LinkDistance + 1, 0, 0);
            WindowTeleport(b, borderSplitChunk); b.pather.StopDead(); b.jobs.StopAll();
            // Draft-control B while it splits off: the camera and selection go with it.
            Current.Game.CurrentMap = old.map; Find.Selector.ClearSelection(); b.drafter.Drafted = true; Find.Selector.Select(b, false);
            var borderSplitWait = Stopwatch.StartNew();
            yield return Until(() => { KeepAlive(Windows.All.SelectMany(w => w.Group).ToList()); return (Windows.All.Count == 2 && !Loading.Busy) || borderSplitWait.Elapsed.TotalSeconds >= 120; });
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(b.Map != old.map && Find.CurrentMap == b.Map && Find.Selector.IsSelected(b) &&
                Find.CameraDriver.MapPosition.DistanceTo(b.Position) < 10f,
                $"windows: camera followed drafted B into its new window (current={Find.CurrentMap?.uniqueID} b={b.Map?.uniqueID} selected={Find.Selector.IsSelected(b)} cam={Find.CameraDriver.MapPosition} b@{b.Position})");
            if (SelfTest.Check(Windows.All.Count == 2 && b.Map != old.map, "windows: border-cell setup split B"))
            {
                var bWin = b.Map.GetComponent<Window>();
                var bRect = bWin.SlotRect(borderSplitChunk.x, borderSplitChunk.z);
                var borderCell = new IntVec3(bRect.minX, 0, bRect.CenterCell.z);
                ClearFixture(bWin.map, CellRect.CenteredOn(borderCell, 3).ClipInsideMap(bWin.map));
                bWin.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                Teleport(b, borderCell); b.pather.StopDead(); b.jobs.StopAll();
                FloodFillerFog.FloodUnfog(b.Position, bWin.map);
                var borderMergeWait = Stopwatch.StartNew();
                yield return Until(() => { KeepAlive(Windows.All.SelectMany(w => w.Group).ToList()); return (Windows.All.Count == 1 && !Loading.Busy) || borderMergeWait.Elapsed.TotalSeconds >= 120; });
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                SelfTest.Check(Windows.All.Count == 1 && old.Group.Count == group.Count, "windows: pawn right up against LinkDistance border cell merged");
                SelfTest.Check(Find.CurrentMap == old.map && b.Map == old.map && Find.Selector.IsSelected(b) && Find.CameraDriver.MapPosition.DistanceTo(b.Position) < 10f,
                    $"windows: camera followed drafted B through the merge (current={Find.CurrentMap?.uniqueID} b={b.Map?.uniqueID} selected={Find.Selector.IsSelected(b)} cam={Find.CameraDriver.MapPosition} b@{b.Position})");
                WindowsInvariant("border cell merged");
            }

            b.drafter.Drafted = false; Find.Selector.ClearSelection(); Current.Game.CurrentMap = old.map;

            // Full-span (Slots - 1) border merge: old spans (Slots - 1 - LinkDistance), B approaches to eastAnchor + LinkDistance.
            var spanHome = old.Center;
            foreach (var p in group) { WindowTeleport(p, spanHome); p.pather.StopDead(); p.jobs.StopAll(); }
            var spanSplitChunk = spanHome + new IntVec3(Windows.LinkDistance + 1, 0, 0);
            WindowTeleport(b, spanSplitChunk); b.pather.StopDead(); b.jobs.StopAll();
            var spanSplitWait = Stopwatch.StartNew();
            yield return Until(() => { KeepAlive(Windows.All.SelectMany(w => w.Group).ToList()); return (Windows.All.Count == 2 && !Loading.Busy) || spanSplitWait.Elapsed.TotalSeconds >= 120; });
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var spanLoaders = new List<Thing>();
            if (SelfTest.Check(Windows.All.Count == 2 && b.Map != old.map, "windows: full-span setup split B"))
            {
                var bWin = b.Map.GetComponent<Window>();
                int span = old.Slots - 1 - Windows.LinkDistance;
                int westOffset = span / 2;
                int eastOffset = span - 1 - westOffset;
                var spanTargetB = spanHome + new IntVec3(eastOffset + Windows.LinkDistance, 0, 0);
                if (!bWin.Owns(spanTargetB.x, spanTargetB.z))
                {
                    var owner = Windows.All.FirstOrDefault(w => w.Owns(spanTargetB.x, spanTargetB.z));
                    if (owner != null) { Handover.Enqueue(owner, bWin, new List<IntVec3> { spanTargetB }); yield return () => !Loading.Busy; }
                    else { Loading.Enqueue("fill", bWin, Windows.FillSlot(bWin, spanTargetB)); yield return () => !Loading.Busy; }
                }
                WindowTeleport(b, spanTargetB); b.pather.StopDead(); b.jobs.StopAll();
                var spanEastChunk = spanHome + new IntVec3(eastOffset, 0, 0);
                if (!old.Owns(spanEastChunk.x, spanEastChunk.z))
                {
                    var owner = Windows.All.FirstOrDefault(w => w.Owns(spanEastChunk.x, spanEastChunk.z));
                    if (owner != null) { Handover.Enqueue(owner, old, new List<IntVec3> { spanEastChunk }); yield return () => !Loading.Busy; }
                    else { Loading.Enqueue("fill", old, Windows.FillSlot(old, spanEastChunk)); yield return () => !Loading.Busy; }
                }
                for (int off = -westOffset; off < eastOffset; off += Windows.LinkDistance)
                {
                    var lc = spanHome + new IntVec3(off, 0, 0);
                    if (!old.Owns(lc.x, lc.z))
                    {
                        var owner = Windows.All.FirstOrDefault(w => w.Owns(lc.x, lc.z));
                        if (owner != null) { Handover.Enqueue(owner, old, new List<IntVec3> { lc }); yield return () => !Loading.Busy; }
                        else { Loading.Enqueue("fill", old, Windows.FillSlot(old, lc)); yield return () => !Loading.Busy; }
                    }
                    var cell = old.SlotRect(lc.x, lc.z).CenterCell;
                    ClearFixture(old.map, CellRect.CenteredOn(cell, 3));
                    var l = ThingMaker.MakeThing(loaderDef); l.SetFaction(Faction.OfPlayer);
                    GenSpawn.Spawn(l, cell, old.map);
                    spanLoaders.Add(l);
                }
                old.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                foreach (var p in group.Where(p => p != b)) { WindowTeleport(p, spanEastChunk); p.pather.StopDead(); p.jobs.StopAll(); }
                var spanMergeWait = Stopwatch.StartNew();
                yield return Until(() => { KeepAlive(Windows.All.SelectMany(w => w.Group).ToList()); return (Windows.All.Count == 1 && !Loading.Busy) || spanMergeWait.Elapsed.TotalSeconds >= 120; });
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                SelfTest.Check(Windows.All.Count == 1 && old.Group.Count == group.Count, "windows: Slots - 1 combined span merged at border");
                WindowsInvariant("full-span border merged");
            }
            foreach (var l in spanLoaders) if (l.Spawned) l.Destroy(DestroyMode.Vanish);

            SelfTest.Check(SelfTest.Errors == 0, $"windows: zero red errors ({SelfTest.Errors})"); CatchUp.Enabled = true;
        }
    }
    // Stands in for a modded zone type: Open World only knows the vanilla (ZoneManager) constructor convention.
    public sealed class SelfTestZone : Zone
    {
        public SelfTestZone() { }
        public SelfTestZone(ZoneManager zoneManager) : base("OW modded zone", zoneManager) { }
        protected override UnityEngine.Color NextZoneColor => UnityEngine.Color.magenta;
    }
}
