using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using RimWorld;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        static void LoaderInvariant(string step)
        {
            string errors = Windows.CheckOwnership();
            SelfTest.Check(errors.Length == 0, "loader: " + step + " ownership " + (errors.Length == 0 ? "OK" : errors));
            foreach (var w in Windows.All)
            {
                SelfTest.Check(w.Fixed ? !Cylinder.On(w.map) && w.map.Size.x == w.Size && w.map.Size.z == w.Size : Cylinder.On(w.map), "loader: " + step + " window geometry and invisible wrap edge intact");
                var bad = w.Group.Select(p => (p, why: w.map.fogGrid.IsFogged(p.Position) ? "fogged" : p.Position.GetRegion(w.map) == null ? "no region" : p.Position.GetRoom(w.map) == null ? "no room"
                    : !p.CanReach(CylinderNeighbours.AddWrap(p.Position, new IntVec3(1, 0, 0), w.map), PathEndMode.Touch, Danger.Deadly) ? "can't reach east" : null)).Where(b => b.why != null)
                    .Select(b => $"{b.p.LabelShort}@{b.p.Position} {b.why} downed={b.p.Downed} job={b.p.CurJobDef?.defName}").ToList();
                SelfTest.Check(bad.Count == 0, "loader: " + step + " colonist fog, regions, rooms and pathing " + string.Join("; ", bad));
                SelfTest.Check(w.map.mapPawns.AllPawnsSpawned.All(p => p.CurJob == null || new[] { p.CurJob.targetA, p.CurJob.targetB, p.CurJob.targetC }.All(t => !t.HasThing || !t.Thing.Spawned || t.Thing.Map == w.map)), "loader: " + step + " jobs have no foreign spawned targets");
            }
        }
        static void LoaderPerf(int windows, int ticks, Stopwatch timer)
            => SelfTest.Info($"perf loader windows={windows} tps={(Find.TickManager.TicksGame - ticks) / timer.Elapsed.TotalSeconds:F1} msPerTick={Find.TickManager.MeanTickTime:F2} privateMB={Process.GetCurrentProcess().PrivateMemorySize64 / 1048576} gcMB={GC.GetTotalMemory(false) / 1048576}");
        public static IEnumerable<Func<bool>> Loader()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            bool catchup = CatchUp.Enabled, split = Windows.AutoSplit, merge = Windows.AutoMerge;
            CatchUp.Enabled = false; Windows.AutoSplit = Windows.AutoMerge = true;
            try
            {
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                var main = Windows.All.First(); var group = main.Group;
                if (!SelfTest.Check(Windows.All.Count == 1 && group.Count > 0, "loader: start window and colonists")) yield break;
                var home = Windows.Chunk(main, group[0]); var center = main.SlotRect(home.x, home.z).CenterCell;
                foreach (var p in group) WindowTeleport(p, home);
                ClearFixture(main.map, CellRect.CenteredOn(center + new IntVec3(5, 0, 0), 3));
                var loader = ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("OpenWorld_ChunkLoader")); loader.SetFaction(Faction.OfPlayer);
                GenSpawn.Spawn(loader, center + new IntVec3(5, 0, 0), main.map);
                main.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); foreach (var p in main.Group) FloodFillerFog.FloodUnfog(p.Position, main.map); // ClearFixture refogs
                int loaderId = loader.thingIDNumber, mainId = main.map.uniqueID, startParentId = main.map.Parent.ID;
                int ticks = Find.TickManager.TicksGame; var timer = Stopwatch.StartNew();
                yield return Until(() => { KeepAlive(Windows.All.SelectMany(w => w.Group).ToList()); return timer.Elapsed.TotalSeconds >= (SelfTest.NoPerf ? 1 : 20); });
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; LoaderPerf(1, ticks, timer);
                SelfTest.Check(Windows.All.Count == 1 && Windows.Loaders(main).Count == 1, "loader: nearby loader stays in one window"); LoaderInvariant("nearby");
                // Leave enough distance for the fixed window to take its east margin by hysteresis.
                var away = home + new IntVec3(Math.Max(Windows.LinkDistance + 1, Windows.Hysteresis + 2), 0, 0);
                // At the smallest widths the return lane extends beyond the initial east edge.
                if (!main.InRange(away.x, away.z))
                {
                    if (!SelfTest.Check(main.Recycle(1, 0) != null, "loader: bring the return lane into range")) yield break;
                    yield return () => !Loading.Busy;
                }
                foreach (var p in group) WindowTeleport(p, away);
                yield return WindowTicks(180);
                // Recycle completion can precede the manager's next pass, which enqueues the split.
                // Observe the requested state and the finished job, rather than only an idle queue.
                yield return Until(() => { KeepAlive(group); return Windows.All.Count == 2 && !Loading.Busy; });
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                if (!SelfTest.Check(Windows.All.Count == 2, "loader: colonists beyond link distance create two windows")) yield break;
                var remote = Windows.All.Single(w => w != main);
                SelfTest.Check(remote.Fixed && remote.Slots == 3 && remote.Recycles == 0 && remote.map.Size == new IntVec3(150, 1, 150) && remote.Group.Count == 0 && remote.Owns(home.x, home.z) && loader.Map == remote.map && remote.map.Parent.def.defName == "OpenWorld_Window", "loader: new groupless window owns loader chunk");
                WorldMapUi.Current.Refresh(true);
                SelfTest.Check(WorldMapUi.Current.Base?.State == WorldBase.SimulationState.Loader
                    && WorldMapUi.Current.Base.Loaded == remote, "loader: world base marker shows loader-backed simulation");
                SelfTest.Check(main.Recycles > 0, "loader: colonist window recycled east"); LoaderInvariant("split");
                // A warm sealed room makes the ticking check independent of the world's season.
                var meatCell = remote.SlotRect(home.x, home.z).CenterCell + new IntVec3(-5, 0, 5);
                ClearFixture(remote.map, CellRect.CenteredOn(meatCell, 3)); BuildWalls(remote.map, CellRect.CenteredOn(meatCell, 2), true);
                var meat = ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("Meat_Cow")); meat.stackCount = 20; GenSpawn.Spawn(meat, meatCell, remote.map);
                remote.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                var rot = meat.TryGetComp<CompRottable>(); float before = rot.RotProgress; ticks = Find.TickManager.TicksGame;
                meatCell.GetRoom(remote.map).Temperature = 21;
                yield return Until(() => { KeepAlive(Windows.All.SelectMany(w => w.Group).ToList()); meatCell.GetRoom(remote.map).Temperature = 21; return Find.TickManager.TicksGame - ticks >= 2000; });
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                SelfTest.Check(rot.RotProgress > before && !ChunkStore.Current.Snapshots.Any(s => s.X == GlobalGrid.Mod(home.x, GlobalGrid.Current.CircumferenceChunks) && s.Z == home.z), $"loader: meat ticks while colonists are away rot={before:F0}->{rot.RotProgress:F0}; chunk never stored");
                var floor = meatCell + new IntVec3(1, 0, 0); FloodFillerFog.FloodUnfog(floor, remote.map);
                SelfTest.Check(floor.Walkable(remote.map) && floor.GetRegion(remote.map) != null && floor.GetRoom(remote.map) != null && Reach(remote.map, meatCell, floor) && !remote.map.fogGrid.IsFogged(floor), "loader: groupless map pathing, regions, room and fog valid");
                ticks = Find.TickManager.TicksGame; timer.Restart();
                yield return Until(() => { KeepAlive(Windows.All.SelectMany(w => w.Group).ToList()); return timer.Elapsed.TotalSeconds >= (SelfTest.NoPerf ? 1 : 20); });
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; LoaderPerf(2, ticks, timer);
                // Save and compare a completed ownership state. Loading continues while paused.
                yield return () => !Loading.Busy;
                var ownership = Windows.All.Select(w => w.DumpOwnership()).ToList();
                var shapes = Windows.All.Select(w => (w.Slots, w.Fixed)).ToList();
                var loaded = Windows.All.SelectMany(w => LoadedHashes(w.map)).ToList(); var stored = StoreHashes();
                var game = Current.Game; GameDataSaveLoader.SaveGame("OpenWorld_loader_selftest"); GameDataSaveLoader.LoadGame("OpenWorld_loader_selftest");
                yield return () => Current.Game != game && Current.ProgramState == ProgramState.Playing && Find.CurrentMap?.GetComponent<Window>().Initialized == true;
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                if (!SelfTest.Check(Windows.All.Count == 2, "loader: two windows survive save/load")) yield break;
                main = Windows.All.Single(w => w.map.uniqueID == mainId); remote = Windows.All.Single(w => w != main); group = main.Group;
                loader = Windows.Loaders(remote).SingleOrDefault(t => t.thingIDNumber == loaderId);
                SelfTest.Check(loader != null && remote.Fixed && remote.Slots == 3 && remote.Recycles == 0 && remote.map.Size == new IntVec3(150, 1, 150) && remote.Group.Count == 0 && remote.Owns(home.x, home.z) && ownership.SequenceEqual(Windows.All.Select(w => w.DumpOwnership())) && shapes.SequenceEqual(Windows.All.Select(w => (w.Slots, w.Fixed))), "loader: loader, groupless window and ownership survive save/load");
                SelfTest.Check(loaded.SequenceEqual(Windows.All.SelectMany(w => LoadedHashes(w.map))) && stored.SequenceEqual(StoreHashes()), "loader: every loaded and stored chunk hash survives save/load"); LoaderInvariant("loaded");
                var fixedMap = remote.map;
                // The fixed window owns the chunk one step east of the loader. Approach it on
                // ordinary walkable ground without carving a path through that foreign slot.
                var border = home + new IntVec3(1, 0, 0);
                var approach = home + new IntVec3(2, 0, 0);
                var laneChunks = Enumerable.Range(approach.x, away.x - approach.x + 1).ToList();
                if (!SelfTest.Check(remote.Owns(border.x, border.z) && laneChunks.All(x => main.Owns(x, home.z)),
                    "loader: return lane ends beside a fixed-owned chunk")) yield break;
                foreach (int x in laneChunks)
                {
                    var rect = main.SlotRect(x, home.z);
                    ClearFixture(main.map, new CellRect(rect.minX, rect.CenterCell.z - 3, rect.Width, 7));
                }
                main.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                var target = main.SlotRect(approach.x, approach.z).CenterCell;
                var start = main.SlotRect(away.x, away.z).CenterCell;
                FloodFillerFog.FloodUnfog(start, main.map);
                foreach (var p in group)
                {
                    Teleport(p, start);
                    p.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, target));
                }
                var mergeWait = Stopwatch.StartNew();
                yield return Until(() =>
                {
                    KeepAlive(Windows.All.SelectMany(w => w.Group).ToList());
                    return (Windows.All.Count == 1 && !Loading.Busy) || mergeWait.Elapsed.TotalSeconds >= 180;
                });
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                SelfTest.Info($"loader: merge wait seconds={mergeWait.Elapsed.TotalSeconds:F1} windows={Windows.All.Count} busy={Loading.Busy} ownsLoader={main.Owns(home.x, home.z)} loaderMap={loader.Map?.uniqueID} " +
                    $"colonist distances=[{string.Join(", ", main.Group.Select(p => Windows.Distance(Windows.Chunk(main, p), home)))}]");
                if (!SelfTest.Check(Windows.All.Count == 1 && main.Owns(home.x, home.z) && loader.Map == main.map && !Find.Maps.Contains(fixedMap), "loader: colonists walk back, absorb fixed window and remove its map")) yield break;
                LoaderInvariant("merged");
                // A player animal beside the loader, in a chunk without colonists, still travels with the group.
                var pet = PawnGenerator.GeneratePawn(PawnKindDefOf.Muffalo, Faction.OfPlayer);
                GenSpawn.Spawn(pet, CellFinder.StandableCellNear(loader.Position, main.map, 3), main.map);
                Windows.Relocate(main, home + new IntVec3(20, 0, 0));
                yield return () => !Loading.Busy; main = group[0].Map.GetComponent<Window>();
                SelfTest.Check(pet.Spawned && pet.Map == main.map, "loader: a player animal beside the loader travels with the group");
                var shrinkWait = Stopwatch.StartNew();
                yield return Until(() => { KeepAlive(group); return (!Loading.Busy && loader.Map?.GetComponent<Window>().Fixed == true && !Find.Maps.Any(m => m.uniqueID == mainId)) || shrinkWait.Elapsed.TotalSeconds >= 180; });
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                SelfTest.Check(Windows.All.Count == 2 && Find.Maps.Count == 2 && loader.Spawned && loader.Map != main.map && loader.Map.GetComponent<Window>().Fixed && loader.Map.GetComponent<Window>().Slots == 3 && !Find.Maps.Any(m => m.uniqueID == mainId) && loader.Map.GetComponent<Window>().Owns(home.x, home.z) && !ChunkStore.Current.Snapshots.Any(s => s.X == GlobalGrid.Mod(home.x, GlobalGrid.Current.CircumferenceChunks) && s.Z == home.z), "loader: fast travel shrinks old loader window, removes start map and keeps chunk loaded"); LoaderInvariant("relocated");
                SelfTest.Check(Find.WorldObjects.Settlements.Any(s => s.ID == startParentId && s.Faction == Faction.OfPlayer && !s.HasMap), "loader: start settlement survives without a map");
                var closed = loader.Map; Current.Game.CurrentMap = closed; loader.Destroy(DestroyMode.Vanish);
                yield return WindowTicks(120); Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                SelfTest.Check(Windows.All.Count == 1 && Find.Maps.Count == 1 && Windows.All[0] == main && !Find.Maps.Contains(closed) && !Find.Maps.Any(m => m.uniqueID == mainId) && Find.CurrentMap == main.map && ChunkStore.Current.Snapshots.Any(s => s.X == GlobalGrid.Mod(home.x, GlobalGrid.Current.CircumferenceChunks) && s.Z == home.z), "loader: destroyed loader removes fixed map, stores chunk and selects travelling map"); LoaderInvariant("closed");
                SelfTest.Check(SelfTest.Errors == 0, $"loader: zero red errors ({SelfTest.Errors})");
            }
            finally { CatchUp.Enabled = catchup; Windows.AutoSplit = split; Windows.AutoMerge = merge; }
        }
    }
}
