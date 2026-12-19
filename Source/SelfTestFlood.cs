using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        // Odyssey floods: vanilla spawns one map-wide Flood controller at map.Center, a cell in
        // whichever chunk the window's centre slot holds (or void, when that slot is foreign).
        public static IEnumerable<Func<bool>> Flood()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var weather = DefDatabase<WeatherDef>.GetNamedSilentFail("TorrentialRain");
            if (!SelfTest.Check(ModsConfig.OdysseyActive && weather != null, "flood: Odyssey torrential rain is loaded")) yield break;
            var map = Find.CurrentMap; var w = map.GetComponent<Window>();
            int slot = map.Center.z / 50 * w.Slots + map.Center.x / 50;
            int cx = w.ChunkX[slot], cz = w.ChunkZ[slot];
            var centre = w.SlotRect(cx, cz);
            void CheckOwnership(string step)
            {
                string errors = Windows.CheckOwnership();
                SelfTest.Check(errors.Length == 0, "flood: " + step + " ownership " + (errors.Length == 0 ? "OK" : errors));
            }
            // Keep the group two slots west, clear of the centre slot that unloads below.
            foreach (var p in w.Group.ToList())
            {
                if (p.drafter != null) { Teleport(p, new IntVec3(centre.minX - 75, 0, centre.CenterCell.z)); continue; }
                p.jobs?.StopAll(); p.Position = CellFinder.StandableCellNear(new IntVec3(centre.minX - 75, 0, centre.CenterCell.z), map, 10); p.Notify_Teleported();
            }
            // A fresh pond on the centre slot's west edge, so the flood has open cells beside the void.
            var pond = CellRect.FromLimits(centre.minX - 3, centre.CenterCell.z - 1, centre.minX - 1, centre.CenterCell.z + 1);
            foreach (var c in pond.ExpandedBy(2))
            {
                if (centre.Contains(c)) continue;
                foreach (var t in c.GetThingList(map).ToList()) if (!(t is Pawn)) t.Destroy(DestroyMode.Vanish);
                map.terrainGrid.SetTerrain(c, pond.Contains(c) ? TerrainDefOf.WaterShallow : TerrainDefOf.Soil);
                map.roofGrid.SetRoof(c, null);
            }
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            SelfTest.Check(pond.Cells.All(c => w.Owns(w.ChunkX[c.z / 50 * w.Slots + c.x / 50], w.ChunkZ[c.z / 50 * w.Slots + c.x / 50])) && map.waterBodyTracker.WaterBodyAt(pond.CenterCell) != null,
                "flood: owned freshwater pond beside the centre slot");
            CheckOwnership("before rain");

            // 1. The centre slot is void when the rain starts (the 2026-12-15 expedition failure).
            FloodUnload(w, cx, cz);
            weather.Worker.OnWeatherStart(map);
            var flood = map.listerThings.ThingsOfDef(ThingDefOf.TorrentialRainFlood).FirstOrDefault();
            SelfTest.Check(flood != null && flood.Spawned && flood.Position == map.Center && VoidEnvironment.IsVoid(map, flood.Position),
                $"flood: torrential rain spawns its flood at the void centre cell {map.Center}");
            CheckOwnership("flood on a void cell");

            // 2. The flood spreads from the pond, but never into the void slot next to it. Only the pond's
            // east edge stays open, so other water bodies can't take the spreads.
            if (flood != null && flood.Spawned)
            {
                var open = (HashSet<IntVec3>[])AccessTools.Field(typeof(RimWorld.Flood), "openCellWeights").GetValue(flood);
                foreach (var set in open) set.Clear();
                for (int z = pond.minZ; z <= pond.maxZ; z++) open[open.Length - 1].Add(new IntVec3(pond.maxX, 0, z));
            }
            var spread = AccessTools.Method(typeof(RimWorld.Flood), "SpreadFlood", Type.EmptyTypes);
            for (int i = 0; i < 200 && flood != null && flood.Spawned; i++) spread.Invoke(flood, null);
            int flooded = pond.ExpandedBy(2).Cells.Count(c => map.terrainGrid.TempTerrainAt(c) != null);
            int voidFlooded = centre.Cells.Count(c => map.terrainGrid.TempTerrainAt(c) != null);
            SelfTest.Check(flooded > 0 && voidFlooded == 0, $"flood: spreads onto {flooded} owned cells and {voidFlooded} void cells");
            CheckOwnership("after spreading");
            var wetCell = pond.ExpandedBy(2).Cells.First(c => map.terrainGrid.TempTerrainAt(c) != null);
            var wetChunk = ChunkSnapshot.Capture(map, new[] { wetCell });
            SelfTest.Check(wetChunk.TerrainTimers.Any(t => t.Id >= 2000), "flood: an active flood gets a recession timer on capture");

            // 3. The centre chunk returns, then unloads again: the flood stays on its map.
            FloodRestore(w, cx, cz);
            CheckOwnership("centre chunk restored under the flood");
            var snapshot = FloodUnload(w, cx, cz);
            SelfTest.Check(flood != null && flood.Spawned && flood.Map == map && !snapshot.Things.Contains(flood),
                "flood: unloading the centre chunk leaves the flood on its map, out of the snapshot");
            CheckOwnership("centre chunk unloaded from under the flood");

            // Save and reload mid-rain: the stored chunk and the flood both survive.
            var stored = StoreHashes();
            GameDataSaveLoader.SaveGame("OpenWorld_flood_selftest");
            var oldGame = Current.Game;
            GameDataSaveLoader.LoadGame("OpenWorld_flood_selftest");
            yield return () => Current.Game != oldGame && Current.ProgramState == ProgramState.Playing && Find.CurrentMap != null && Find.CurrentMap != map && Find.CurrentMap.GetComponent<Window>().Initialized;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            map = Find.CurrentMap; w = map.GetComponent<Window>();
            var floods = map.listerThings.ThingsOfDef(ThingDefOf.TorrentialRainFlood);
            flood = floods.FirstOrDefault();
            SelfTest.Check(stored.Count > 0 && stored.SequenceEqual(StoreHashes()) && floods.Count == 1 && flood.Position == map.Center,
                "flood: stored chunk contents and the active flood survive save/load");
            CheckOwnership("after save/load");
            FloodRestore(w, cx, cz);

            // 4. The rain ends: vanilla finds and destroys the flood.
            weather.Worker.OnWeatherEnd(map);
            SelfTest.Check(flood != null && flood.Destroyed && !map.listerThings.ThingsOfDef(ThingDefOf.TorrentialRainFlood).Any(),
                "flood: rain end destroys the flood");
            CheckOwnership("after rain");
            // 5. Let vanilla seed real river banks, then reuse the west slot for a dry chunk.
            int west = w.LiveX;
            var river = w.SlotRect(west, cz).CenterCell;
            var retained = w.SlotRect(west + 1, cz).CenterCell;
            foreach (var bank in new[] { river, retained })
            {
                foreach (var c in CellRect.CenteredOn(bank, 2))
                {
                    foreach (var t in c.GetThingList(map).ToList()) if (!(t is Pawn)) t.Destroy(DestroyMode.Vanish);
                    map.terrainGrid.SetTerrain(c, c == bank ? TerrainDefOf.WaterMovingShallow : TerrainDefOf.Soil);
                }
            }
            var seasonal = (SeasonalFlood)GenSpawn.Spawn(ThingDefOf.SeasonalFlood, map.Center, map);
            var weights = (HashSet<IntVec3>[])AccessTools.Field(typeof(RimWorld.Flood), "openCellWeights").GetValue(seasonal);
            if (!SelfTest.Check(seasonal.Spawned && weights.Any(s => s.Contains(river)) && weights.Any(s => s.Contains(retained)),
                "flood: seasonal flood seeded both river banks")) yield break;
            foreach (var set in weights) set.RemoveWhere(c => c != river && c != retained);
            if (!SelfTest.Check(w.Recycle(1, 0) != null, "flood: recycle the west river slot")) yield break;
            yield return () => !Loading.Busy;
            SelfTest.Check(seasonal.Spawned && weights.Any(s => s.Contains(retained))
                && !weights.Any(s => s.Contains(river)), "flood: unload prunes only the departed seasonal source");
            var dry = CellRect.CenteredOn(river, 2);
            foreach (var c in dry)
            {
                foreach (var t in c.GetThingList(map).ToList()) if (!(t is Pawn)) t.Destroy(DestroyMode.Vanish);
                map.terrainGrid.SetTerrain(c, TerrainDefOf.Soil);
            }
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            SelfTest.Check(w.Owns(west + w.Slots, cz) && dry.Cells.All(c => c.GetTerrain(map) == TerrainDefOf.Soil),
                "flood: replacement owns the dry river coordinates");
            CheckOwnership("dry replacement");
            // Leave only a stale source, if present, so a random choice cannot mask the bug.
            var retainedSet = weights.FirstOrDefault(s => s.Remove(retained));
            spread.Invoke(seasonal, null);
            SelfTest.Check(dry.Cells.All(c => map.terrainGrid.TempTerrainAt(c) == null),
                "flood: former river cannot spread into the dry replacement");
            retainedSet?.Add(retained);
            spread.Invoke(seasonal, null);
            SelfTest.Check(GenAdj.CardinalDirections.Any(d => map.terrainGrid.TempTerrainAt(retained + d) == TerrainDefOf.ShallowFloodwater),
                "flood: surviving seasonal river still spreads");
            seasonal.Destroy();
            SelfTest.Check(SelfTest.Errors == 0, $"flood: no errors logged ({SelfTest.Errors})");
        }

        // The recycle path for one owned slot: capture, clear to void, store, disown.
        static ChunkSnapshot FloodUnload(Window w, int x, int z)
        {
            var snapshot = ChunkSnapshot.Capture(w.map, w.SlotRect(x, z));
            foreach (var _ in ChunkSnapshot.UnloadManySteps(w.map, new[] { snapshot }, clearToVoid: true)) { }
            ChunkStore.Current.Put(x, z, snapshot); w.SetOwned(x, z, false);
            w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            return snapshot;
        }

        static void FloodRestore(Window w, int x, int z)
        {
            ChunkStore.Current.Take(x, z).Restore(w.map); w.SetOwned(x, z, true);
            w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
        }
    }
}
