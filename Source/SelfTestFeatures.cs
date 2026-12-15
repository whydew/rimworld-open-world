using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        // Vanilla map features that Open World places per chunk: steam geysers, ruins and ancient dangers.
        public static IEnumerable<Func<bool>> Features()
        {
            foreach (var w in WaitForGame()) yield return w;
            var map = Find.CurrentMap; var window = map.GetComponent<Window>(); var generator = window.Generator;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; window.AutoMove = false;
            CellRect ChunkOf(IntVec3 c) => new CellRect(c.x / 50 * 50, c.z / 50 * 50, 50, 50);
            IntVec3 Address(IntVec3 c) { int slot = c.z / 50 * window.Slots + c.x / 50; return new IntVec3(window.ChunkX[slot], 0, window.ChunkZ[slot]); }
            int Placed(string def) => ChunkFeatures.Placed.TryGetValue(def, out int n) ? n : 0;
            SelfTest.Info($"features: {ChunkFeatures.Chunks} chunks scattered, placed " + string.Join(" ", ChunkFeatures.Placed.Select(p => p.Key + "=" + p.Value)));

            // Start-only features: vanilla places one of each on the starting map (each needs its DLC).
            var startOnly = new[] { "Plant_TreeAnima", "AncientExostriderRemains", "VoidMonolith" }.Select(n => DefDatabase<ThingDef>.GetNamedSilentFail(n)).Where(d => d != null).ToList();
            void CheckStartOnly(Map m, string when)
            {
                foreach (var def in startOnly)
                    SelfTest.Check(m.listerThings.ThingsOfDef(def).Count == 1, $"features: {when} has one {def.defName} ({m.listerThings.ThingsOfDef(def).Count})");
                if (ModsConfig.AnomalyActive)
                    SelfTest.Check(Find.Anomaly.monolith != null && Find.Anomaly.monolith.Spawned && Find.Anomaly.monolith.Map == m, $"features: {when}: Anomaly tracks the spawned monolith");
            }
            SelfTest.Info($"features: start-only defs {string.Join(", ", startOnly.Select(d => d.defName))}");
            CheckStartOnly(map, "start window");
            var geysers = map.listerThings.ThingsOfDef(ThingDefOf.SteamGeyser);
            SelfTest.Check(geysers.Count > 0, $"features: start window has {geysers.Count} steam geysers");
            SelfTest.Check(geysers.All(g => g.OccupiedRect().Cells.All(ChunkOf(g.Position).Contains)), "features: every geyser lies inside one chunk");
            SelfTest.Check(Placed("ScatterRuinsSimple") > 0, $"features: start window has {Placed("ScatterRuinsSimple")} ruins");

            // Ancient dangers are rare (about one per 85 chunks) and need natural rock next to them. Force one into a chunk
            // away from the colonists, with a small outcrop at its centre in case this map is flat.
            var rocky = Enumerable.Range(0, window.Slots * window.Slots).Select(i => new CellRect(i % window.Slots * 50, i / window.Slots * 50, 50, 50))
                .Where(r => Windows.Distance(Address(r.CenterCell), window.Center) > 1)
                .OrderByDescending(r => r.Cells.Count(c => c.GetEdifice(map)?.def.building?.isNaturalRock == true)).First();
            foreach (var c in CellRect.CenteredOn(rocky.CenterCell, 2)) if (c.GetEdifice(map) == null) GenSpawn.Spawn(DefDatabase<ThingDef>.GetNamed("Granite"), c, map);
            int caskets = map.listerThings.ThingsOfDef(ThingDefOf.AncientCryptosleepCasket).Count;
            var rockyAddress = Address(rocky.CenterCell);
            ChunkFeatures.Generate(map, rocky, 12345, GlobalGrid.Current.TileAtChunk(rockyAddress.x, rockyAddress.z), force: "ScatterShrines");
            var shrine = map.listerThings.ThingsOfDef(ThingDefOf.AncientCryptosleepCasket).Where(t => rocky.Contains(t.Position)).ToList();
            SelfTest.Check(map.listerThings.ThingsOfDef(ThingDefOf.AncientCryptosleepCasket).Count > caskets && shrine.All(t => t.OccupiedRect().Cells.All(rocky.Contains)),
                $"features: an ancient danger fits inside chunk {rockyAddress} ({shrine.Count} caskets)");
            SelfTest.Check(map.listerThings.ThingsOfDef(ThingDefOf.RectTrigger).Where(t => rocky.Contains(t.Position)).All(t => rocky.Contains(((RectTrigger)t).Rect.Min) && rocky.Contains(((RectTrigger)t).Rect.Max)),
                "features: the ancient danger's warning trigger lies inside its chunk");
            map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            foreach (var w in Screenshot("features_shrine", rocky.CenterCell, 30)) yield return w;

            // Same seed, same contents: regenerate a chunk with a geyser and compare with its first generation.
            var geyser = geysers.FirstOrDefault(g => generator.InitialHashes.ContainsKey(Address(g.Position)) && Windows.Distance(Address(g.Position), window.Center) > 1);
            if (SelfTest.Check(geyser != null, "features: a generated chunk away from the colonists has a geyser"))
            {
                var rect = ChunkOf(geyser.Position); var address = Address(geyser.Position);
                foreach (var t in map.listerThings.AllThings.Where(t => rect.Contains(t.Position)).ToList()) { if (t.def.destroyable) t.Destroy(DestroyMode.Vanish); else t.DeSpawn(); }
                generator.Generate(map, address.x, address.z, rect);
                SelfTest.Check(generator.InitialHashes[address] == ChunkGenerator.ContentHash(map, rect) && rect.Cells.Any(c => c.GetFirstThing(map, ThingDefOf.SteamGeyser) != null),
                    $"features: regenerating chunk {address} rebuilds the same geyser and contents");
                // Snapshot round trip.
                ulong before = ChunkGenerator.ContentHash(map, rect);
                var snapshot = ChunkSnapshot.Capture(map, rect);
                ChunkSnapshot.UnloadMany(map, new[] { snapshot });
                snapshot.Restore(map);
                SelfTest.Check(before == ChunkGenerator.ContentHash(map, rect), "features: a chunk with a geyser survives unload and restore");
            }
            foreach (var w in Screenshot("features_geyser", geyser?.Position ?? window.StartCell, 25)) yield return w;

            // Exploring: chunks generated later get features too.
            int geysersBefore = Placed("SteamGeysers"), ruinsBefore = Placed("ScatterRuinsSimple");
            var startCenter = window.Center;
            Windows.Relocate(window, startCenter + new IntVec3(40, 0, 0)); yield return () => !Loading.Busy;
            map = Find.CurrentMap; window = map.GetComponent<Window>(); window.AutoMove = false;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(Windows.Distance(window.Center, startCenter) >= 30, $"features: relocated to fresh ground at {window.Center}");
            SelfTest.Info($"features: {ChunkFeatures.Chunks} chunks scattered, placed after exploring " + string.Join(" ", ChunkFeatures.Placed.Select(p => p.Key + "=" + p.Value)));
            SelfTest.Check(map.listerThings.ThingsOfDef(ThingDefOf.SteamGeyser).Count > 0 && Placed("SteamGeysers") > geysersBefore,
                $"features: freshly explored chunks have {map.listerThings.ThingsOfDef(ThingDefOf.SteamGeyser).Count} geysers");
            SelfTest.Check(Placed("ScatterRuinsSimple") > ruinsBefore, $"features: freshly explored chunks have {Placed("ScatterRuinsSimple") - ruinsBefore} new ruins");

            // Stored and loaded chunks keep their features through save/load.
            var storedHashes = StoreHashes(); var loadedHashes = LoadedHashes(map);
            int storedGeysers = ChunkStore.Current.Snapshots.Sum(s => s.Things.Count(t => t.def == ThingDefOf.SteamGeyser));
            SelfTest.Check(storedGeysers > 0, $"features: the stored start chunks hold {storedGeysers} geysers");
            string saveName = "OpenWorld_features_selftest";
            GameDataSaveLoader.SaveGame(saveName);
            var oldGame = Current.Game;
            GameDataSaveLoader.LoadGame(saveName);
            yield return () => Current.Game != oldGame && Current.ProgramState == ProgramState.Playing && Find.CurrentMap != null && Find.CurrentMap != map && Find.CurrentMap.GetComponent<Window>().Initialized;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            map = Find.CurrentMap; map.GetComponent<Window>().AutoMove = false;
            SelfTest.Check(storedHashes.SequenceEqual(StoreHashes()) && loadedHashes.SequenceEqual(LoadedHashes(map)), "features: stored and loaded chunks survive save/load");
            SelfTest.Check(ChunkStore.Current.Snapshots.Sum(s => s.Things.Count(t => t.def == ThingDefOf.SteamGeyser)) == storedGeysers, "features: stored geysers survive save/load");

            // Back home after leaving, saving and loading: the start-only features come back from their snapshots.
            window = map.GetComponent<Window>();
            Windows.Relocate(window, startCenter); yield return () => !Loading.Busy;
            map = Find.CurrentMap; map.GetComponent<Window>().AutoMove = false;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            CheckStartOnly(map, "the start window after a round trip and save/load");
            SelfTest.Check(SelfTest.Errors == 0, $"features: zero red errors ({SelfTest.Errors})");
        }
    }
}
