using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        static void TravelInvariant(string step, string prefix = "travel")
        {
            string errors = Windows.CheckOwnership();
            SelfTest.Check(errors.Length == 0, prefix + ": " + step + " ownership " + (errors.Length == 0 ? "OK" : errors));
            foreach (var w in Windows.All)
            {
                SelfTest.Check(w.Group.All(p => !w.map.fogGrid.IsFogged(p.Position) && p.Position.GetRegion(w.map) != null && p.Position.GetRoom(w.map) != null), prefix + ": " + step + " travellers have fog, regions and rooms");
                SelfTest.Check(w.map.mapPawns.AllPawnsSpawned.All(p => p.CurJob == null || new[] { p.CurJob.targetA, p.CurJob.targetB, p.CurJob.targetC }.All(t => !t.HasThing || !t.Thing.Spawned || t.Thing.Map == w.map)), prefix + ": " + step + " jobs have no foreign spawned targets");
            }
        }
        // A 1x1 door's rotation is redrawn from its walls every frame (Building_Door.DoorPreDraw), so it is not compared.
        static List<string> SettlementLines(Map map, IntVec3 chunk)
        {
            var rect = map.GetComponent<Window>().SlotRect(chunk.x, chunk.z);
            // Packed rock is reconstructed from its cell and properties, with a fresh thing ID.
            string Identity(Building b) => b is Mineable && b.Faction == null && b.HitPoints == b.MaxHitPoints ? "rock" : b.ThingID;
            return rect.Cells.Select(c => $"{c}:{c.GetTerrain(map).defName}:{c.GetRoof(map)?.defName}")
                .Concat(map.listerThings.AllThings.OfType<Building>().Where(b => rect.Contains(b.Position)).OrderBy(b => b.Position.z).ThenBy(b => b.Position.x).ThenBy(Identity)
                    .Select(b => $"{Identity(b)}:{b.def.defName}:{b.Stuff?.defName}:{b.Position}:{(b is Building_Door && b.def.size == IntVec2.One ? "door" : b.Rotation.AsInt.ToString())}:{b.HitPoints}")).ToList();
        }
        static bool Defended(Window w, Destination d, bool defend = true)
        {
            var rect = w.SlotRect(d.Chunk.x, d.Chunk.z); var faction = d.Settlement.Faction;
            var pawns = w.map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == faction && p.RaceProps.Humanlike && rect.Contains(p.Position)).ToList();
            return pawns.Count > 0 && pawns.All(p => p.GetLord() != null && (!defend || p.GetLord().LordJob is LordJob_DefendBase));
        }
        public static IEnumerable<Func<bool>> Travel()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; CatchUp.Enabled = false;
            bool savedFastTravel = FastTravel.Enabled;
            SelfTest.Check(!FastTravel.Enabled, "travel: fast travel starts opt-in (disabled by default)");
            FastTravel.Enabled = true;
            try
            {
            Windows.AutoSplit = Windows.AutoMerge = false;
            var w = Find.CurrentMap.GetComponent<Window>(); w.AutoMove = false;
            var group = w.Group.Where(p => p.IsColonistPlayerControlled).ToList();
            if (!SelfTest.Check(group.Count >= 2, "travel: at least two colonists")) yield break;
            var destinations = Destinations.Current; destinations.Ensure(); var home = destinations.Entries.Single(d => d.Landing);
            SelfTest.Check(home.Discovered && Windows.Distance(home.Chunk, Windows.Chunk(w, group[0])) <= 1, "travel: Landing site discovered at start chunk");
            var settlements = Find.WorldObjects.Settlements.Where(s => s.Faction != null && s.Faction != Faction.OfPlayer && s.Tile.Layer == Find.WorldGrid.Surface && !GlobalGrid.Current.IsPolar(Destinations.Address(s.Tile).z)).ToList();
            var landmarks = Landmarks.All.Where(p => p.Key.Layer == Find.WorldGrid.Surface && !GlobalGrid.Current.IsPolar(Destinations.Address(p.Key).z)).ToList();
            SelfTest.Check(settlements.All(s => destinations.Entries.Any(d => d.Settlement == s)) && landmarks.All(p => destinations.Entries.Any(d => d.Settlement == null && !d.Landing && d.Tile == p.Key.tileId)) && destinations.Entries.Count == settlements.Count + landmarks.Count + 1,
                "travel: every surface non-player settlement and landmark has a destination");
            SelfTest.Check(FastTravel.Offered.SequenceEqual(destinations.Entries.Where(d => d.Discovered)), "travel: world targeting offers exactly discovered destinations");
            SelfTest.Check(FastTravel.Refusal(w, home) != null, "travel: refuses a destination already within one chunk");
            // Pick a peaceful town far enough away to unload home; hostile towns correctly prevent the trip home.
            var town = destinations.Entries.Where(d => d.Settlement != null && !d.Settlement.Faction.HostileTo(Faction.OfPlayer) && !d.Discovered && Windows.Distance(d.Chunk, home.Chunk) > 20 && !GlobalGrid.Current.IsPolar(d.Chunk.z - 3))
                .OrderBy(d => Windows.Distance(d.Chunk, home.Chunk)).FirstOrDefault();
            var pets = Windows.Travellers(w).Where(p => p.RaceProps.Animal).Select(p => p.thingIDNumber).ToArray();
            foreach (var p in group) WindowTeleport(p, home.Chunk);
            var marked = home.Chunk + new IntVec3(2, 0, 0); var rect = w.SlotRect(marked.x, marked.z); var steelCell = rect.CenterCell;
            ClearFixture(w.map, rect);
            foreach (var c in rect) w.map.terrainGrid.SetTerrain(c, TerrainDefOf.Concrete);
            var steel = ThingMaker.MakeThing(ThingDefOf.Steel); steel.stackCount = 37; GenSpawn.Spawn(steel, steelCell, w.map);
            var stockpile = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, w.map.zoneManager) { label = "OW travel marked" };
            w.map.zoneManager.RegisterZone(stockpile); stockpile.AddCell(steelCell);
            w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); var markedLines = MarkedLines(w.map, steelCell);
            var animal = PawnGenerator.GeneratePawn(DefDatabase<PawnKindDef>.GetNamed("Deer")); animal.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(animal, group[0].Position, w.map); int animalId = animal.thingIDNumber;
            group[0].drafter.Drafted = true;
            int homeMapId = w.map.uniqueID, startParentId = w.map.Parent.ID, groupCount = group.Count;
            if (town == null) SelfTest.Info("travel: no reachable peaceful undiscovered settlement far enough from home; skipping settlement trip steps 2-5");
            else
            {
                SelfTest.Check(FastTravel.Refusal(w, town) != null, "travel: undiscovered town is refused");
                Current.Game.CurrentMap = w.map; Find.Selector.ClearSelection(); Find.Selector.Select(group[0], false);
                Windows.Relocate(w, town.Chunk + new IntVec3(0, 0, -3));
                yield return () => !Loading.Busy; w = group[0].Map.GetComponent<Window>();
                SelfTest.Check(Find.CurrentMap == w.map && Find.Selector.IsSelected(group[0]) && Find.CameraDriver.MapPosition.DistanceTo(group[0].Position) < 10f,
                    $"travel: camera and selection followed drafted colonist to the new window (selected={Find.Selector.IsSelected(group[0])} cam={Find.CameraDriver.MapPosition} pawn@{group[0].Position})");
                SelfTest.Check(w.Owns(town.Chunk.x, town.Chunk.z) && !town.Discovered, "travel: settlement generated three chunks north, still undiscovered");
                SelfTest.Check(w.map.listerThings.AllThings.OfType<Building>().Any(b => b.Faction == town.Settlement.Faction && w.SlotRect(town.Chunk.x, town.Chunk.z).Contains(b.Position)), "travel: settlement has faction buildings");
                SelfTest.Check(Defended(w, town, false), "travel: settlement has faction pawns with lords");
                var townLines = SettlementLines(w.map, town.Chunk);
                SelfTest.Info($"travel: town chunk {town.Chunk} slot centre {w.SlotRect(town.Chunk.x, town.Chunk.z).CenterCell}; travellers at {string.Join(" ", group.Select(p => p.Position))}");
                // The base is still fogged (undiscovered); draw it without fog for the evidence shot.
                DebugViewSettings.drawFog = false;
                foreach (var wait in Screenshot("travel_town", w.SlotRect(town.Chunk.x, town.Chunk.z).CenterCell, 45)) yield return wait;
                DebugViewSettings.drawFog = true;
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                WindowTeleport(group[0], town.Arrival); yield return WindowTicks(30); Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                SelfTest.Check(town.Discovered && FastTravel.Offered.Contains(town), "travel: approach discovers town and unlocks fast travel");
                SelfTest.Check(FastTravel.Go(w, home), "travel: fast travel home accepted");
                yield return () => !Loading.Busy; w = group[0].Map.GetComponent<Window>();
                SelfTest.Check(Windows.All.Count == 1 && group.All(p => p.Map == w.map && Windows.Distance(Windows.Chunk(w, p), home.Chunk) <= 1), "travel: one window and every colonist home");
                SelfTest.Check(SameMarked(markedLines, w.map, steelCell) && w.map.zoneManager.AllZones.Any(z => z.RenamableLabel == "OW travel marked" && z.ContainsCell(steelCell)), "travel: home marked chunk and stockpile restored identically");
                SelfTest.Check(ChunkStore.Current.Snapshots.Any(s => s.X == town.Chunk.x && s.Z == town.Chunk.z), "travel: settlement chunk stored after departure");
                SelfTest.Check(animal.Spawned && animal.Map == w.map && Windows.Distance(Windows.Chunk(w, animal), home.Chunk) <= 1 && group[0].Drafted, "travel: player animal travels with group and drafted state survives");
                TravelInvariant("home");
                SelfTest.Check(FastTravel.Go(w, town), "travel: fast travel to discovered town accepted");
                yield return () => !Loading.Busy; w = group[0].Map.GetComponent<Window>();
                SelfTest.Check(group.All(p => Windows.Chunk(w, p) == town.Arrival), "travel: travellers arrive in chunk south of settlement");
                var restoredLines = SettlementLines(w.map, town.Chunk);
                if (!SelfTest.Check(townLines.SequenceEqual(restoredLines), "travel: settlement buildings and terrain identical after restore"))
                    SelfTest.Info($"travel: settlement diff before-only: {string.Join(" | ", townLines.Except(restoredLines).Take(8))}; after-only: {string.Join(" | ", restoredLines.Except(townLines).Take(8))}");
                SelfTest.Check(Defended(w, town), "travel: restored settlement pawns regain defend lord");
                TravelInvariant("town restored");
            }
            var savedDestinations = destinations.Entries.Select(d => $"{d.Name}:{d.Tile}:{d.Chunk}:{d.Discovered}:{d.Settlement?.ID}").ToList();
            bool removedHome = town != null;
            SelfTest.Check(Find.Maps.Any(m => m.uniqueID == homeMapId) == !removedHome && Find.Maps.Count == 1,
                "travel: departed start map is removed with no idle shell");
            var loadedHashes = LoadedHashes(w.map); var storedHashes = StoreHashes();
            var game = Current.Game; GameDataSaveLoader.SaveGame("OpenWorld_travel_selftest"); GameDataSaveLoader.LoadGame("OpenWorld_travel_selftest");
            yield return () => Current.Game != game && Current.ProgramState == ProgramState.Playing && Find.CurrentMap?.GetComponent<Window>().Initialized == true;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            w = Windows.All.Single(); w.AutoMove = false; destinations = Destinations.Current; destinations.Ensure(); home = destinations.Entries.Single(d => d.Landing);
            SelfTest.Check(savedDestinations.SequenceEqual(destinations.Entries.Select(d => $"{d.Name}:{d.Tile}:{d.Chunk}:{d.Discovered}:{d.Settlement?.ID}")), "travel: destinations, settlement references and discovery survive save/load");
            SelfTest.Check(loadedHashes.SequenceEqual(LoadedHashes(w.map)) && storedHashes.SequenceEqual(StoreHashes()), "travel: every loaded and stored chunk hash survives save/load");
            TravelInvariant("loaded");
            var start = Find.WorldObjects.Settlements.SingleOrDefault(s => s.ID == startParentId);
            SelfTest.Check(start != null && start.Faction == Faction.OfPlayer && start.HasMap == !removedHome &&
                Find.Maps.Any(m => m.uniqueID == homeMapId) == !removedHome && Find.Maps.Count == 1,
                "travel: start settlement and removed-map state survive save/load without an idle shell");
            SelfTest.Check(pets.All(id => Windows.Travellers(w).Count(p => p.thingIDNumber == id) == 1),
                $"travel: all {pets.Length} original player animals survive setup, travel and reload");
            SelfTest.Check(w.map.mapPawns.AllPawnsSpawned.Any(p => p.thingIDNumber == animalId && p.Faction == Faction.OfPlayer), "travel: travelling player animal survives save/load");
            Windows.Relocate(w, home.Chunk);
            yield return () => !Loading.Busy; w = Windows.LastBuilt; group = w.Group.Where(p => p.IsColonistPlayerControlled).ToList();
            // Exercise normal simulation immediately after relocation as well as the later ultrafast run.
            Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
            int normalTicks = Find.TickManager.TicksGame;
            var normalTimer = Stopwatch.StartNew(); double lastNormalFrame = 0, worstNormalFrame = 0;
            yield return () =>
            {
                double now = normalTimer.Elapsed.TotalMilliseconds;
                if (lastNormalFrame > 0) worstNormalFrame = Math.Max(worstNormalFrame, now - lastNormalFrame);
                lastNormalFrame = now;
                KeepAlive(group); Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
                return now >= 5000;
            };
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Info($"perf travel1x tps={(Find.TickManager.TicksGame - normalTicks) / normalTimer.Elapsed.TotalSeconds:F1} worstFrameMs={worstNormalFrame:F1} msPerTick={Find.TickManager.MeanTickTime:F2} gcMB={GC.GetTotalMemory(false) / 1048576} privateMB={Process.GetCurrentProcess().PrivateMemorySize64 / 1048576}");
            SelfTest.CheckTiming(worstNormalFrame <= 351, $"travel: post-relocate 1x worst frame {worstNormalFrame:F1} ms <= 351 ms");
            TravelInvariant("relocate 1x");
            foreach (var p in group) WindowTeleport(p, home.Chunk);
            Windows.AutoSplit = true; Windows.AutoMerge = true;
            var b = group.Last(); WindowTeleport(b, home.Chunk + new IntVec3(Windows.LinkDistance + 1, 0, 0));
            yield return WindowTicks(90); Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            if (SelfTest.Check(Windows.All.Count == 2 && b.Map != w.map, "travel: colonist six chunks away splits into second window"))
            {
                var split = b.Map.GetComponent<Window>();
                SelfTest.Check(FastTravel.Go(split, home), "travel: split group fast travels home");
                yield return WindowTicks(90); Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                var mergeWait = Stopwatch.StartNew();
                yield return Until(() => (Windows.All.Count == 1 && !Loading.Busy) || mergeWait.Elapsed.TotalSeconds >= 120);
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                SelfTest.Check(Windows.All.Count == 1 && Find.Maps.Count == 1 && b.Map == w.map && b.Map.mapPawns.FreeColonistsSpawned.Count == groupCount, "travel: split group merges into home window without an idle shell");
            }
            w = Windows.All.First(); TravelInvariant("merged");
            SelfTest.Check(w.Group.All(p => p.CanReach(w.Group[0], PathEndMode.Touch, Danger.Deadly)), "travel: reunited group can path after relocation and merge");
            Current.Game.CurrentMap = w.map;
            Find.World.renderer.wantedMode = WorldRenderMode.Planet; PlanetLayer.Selected = Find.WorldGrid.Surface; Find.WorldCameraDriver.JumpTo(home.Tile);
            WorldOverlay.Invalidate(); WorldOverlay.Current.RegenerateNow();
            var overlay = WorldOverlay.Current;
            SelfTest.Check(overlay.ExploredTiles > 0 && overlay.WindowCount == Windows.All.Count && overlay.DiscoveredCount == destinations.Entries.Count(d => d.Discovered), "travel: overlay reports explored tiles, windows and discovered destinations");
            SelfTest.Info($"travel: overlay exploredTiles={overlay.ExploredTiles} windows={overlay.WindowCount} discoveredDestinations={overlay.DiscoveredCount}");
            foreach (var wait in Screenshot("travel_world", w.Group[0].Position, 70)) yield return wait;
            Find.World.renderer.wantedMode = WorldRenderMode.None;
            int ticks = Find.TickManager.TicksGame; var timer = Stopwatch.StartNew();
            yield return Until(() => { KeepAlive(w.Group); return timer.Elapsed.TotalSeconds >= (SelfTest.NoPerf ? 1 : 10); });
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Info($"perf travel tps={(Find.TickManager.TicksGame - ticks) / timer.Elapsed.TotalSeconds:F1} msPerTick={Find.TickManager.MeanTickTime:F2} gcMB={GC.GetTotalMemory(false) / 1048576} privateMB={Process.GetCurrentProcess().PrivateMemorySize64 / 1048576}");
            SelfTest.Check(SelfTest.Errors == 0, $"travel: zero red errors ({SelfTest.Errors})"); CatchUp.Enabled = true;
            }
            finally { FastTravel.Enabled = savedFastTravel; }
        }
    }
}
