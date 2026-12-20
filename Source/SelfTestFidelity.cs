using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        static void FidelityClimate(Window w, string phase)
        {
            var wanted = GlobalGrid.Current.TileAtChunk(w.Center.x, w.Center.z);
            SelfTest.Check(w.map.Tile == Windows.FreeTile(wanted, w.map.Parent), $"fidelity: {phase} parent follows centre tile {wanted}");
            float expected = Find.World.tileTemperatures.GetOutdoorTemp(w.map.Tile);
            SelfTest.Check(Math.Abs(w.map.mapTemperature.OutdoorTemp - expected) < 0.01f, $"fidelity: {phase} outdoor temperature matches tile ({expected:F1})");
            var cached = (PlanetTile)AccessTools.Field(typeof(MapPlantGrowthRateCalculator), "tile").GetValue(w.map.plantGrowthRateCalculator);
            SelfTest.Check(cached == w.map.Tile, $"fidelity: {phase} plant growth calculator uses current tile");
        }
        public static IEnumerable<Func<bool>> Fidelity()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; CatchUp.Enabled = false; Windows.AutoSplit = Windows.AutoMerge = false;
            var w = Find.CurrentMap.GetComponent<Window>(); w.AutoMove = false;
            var group = w.Group.Where(p => p.IsColonistPlayerControlled).ToList();
            if (!SelfTest.Check(group.Count > 0, "fidelity: start group exists")) yield break;
            var destinations = Destinations.Current; destinations.Ensure();
            float startTemp = Find.WorldGrid[w.map.Tile].temperature;
            float Difference(Destination d) => Math.Abs(Find.WorldGrid[d.Tile].temperature - startTemp);
            var choices = destinations.Entries.Where(d => !d.Landing && Windows.Distance(d.Chunk, w.Center) > 15).OrderByDescending(Difference).ToList();
            var contrast = choices.FirstOrDefault(d => d.Settlement == null && Difference(d) >= 10) ?? choices.FirstOrDefault();
            FidelityClimate(w, "start"); TravelInvariant("start", "fidelity");
            var tiles = new List<int> { w.map.Tile.tileId }; int recycles = w.Recycles, seen = recycles;
            w.AutoMove = true; w.WalkGroup(1, 0, 6, group); var walking = Stopwatch.StartNew();
            yield return Until(() =>
            {
                KeepAlive(group);
                if (!Loading.Busy && w.Recycles != seen)
                {
                    seen = w.Recycles; tiles.Add(w.map.Tile.tileId); FidelityClimate(w, "recentre " + (seen - recycles)); TravelInvariant("recentre", "fidelity");
                }
                return !Loading.Busy && (!w.Walking || walking.Elapsed.TotalSeconds >= 600);
            });
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; w.AutoMove = false;
            SelfTest.Info("fidelity: walking tile sequence=" + string.Join(",", tiles));
            SelfTest.Check(w.Recycles - recycles >= 3, "fidelity: walk recentred at least three times");
            SelfTest.Check(tiles.Distinct().Count() > 1, "fidelity: climate tile changed while walking"); TravelInvariant("walk", "fidelity");
            if (!SelfTest.Check(contrast != null, "fidelity: climate contrast destination exists")) yield break;
            destinations.Discover(contrast);
            var oldWeather = w.map.weatherManager.curWeather;
            SelfTest.Info($"fidelity: travelling to {contrast.Name} tile={contrast.Tile} averageTempDifference={Difference(contrast):F1}");
            Windows.Relocate(w, contrast.Arrival, contrast);
            yield return () => !Loading.Busy;
            w = group[0].Map.GetComponent<Window>(); w.AutoMove = false;
            FidelityClimate(w, "fast travel");
            SelfTest.Check(w.map.Biome.baseWeatherCommonalities.Any(r => r.weather == w.map.weatherManager.curWeather && r.commonality > 0) ||
                oldWeather != w.map.weatherManager.curWeather, "fidelity: new biome has valid current weather or started new weather");
            TravelInvariant("fast travel", "fidelity");
            var landmark = destinations.Entries.Where(d => !d.Landing && d.Settlement == null && !ChunkStore.Current.BuiltLandmarks.Contains(d.Tile) &&
                Landmarks.Area(d.Tile).All(c => !Landmarks.Generated(c))).OrderBy(d => Find.World.landmarks[new PlanetTile(d.Tile, Find.WorldGrid.Surface)]?.def.mutatorChances.Any(m => m.mutator.Worker is TileMutatorWorker_Lake) == true ? 0 : 1)
                .ThenBy(d => Windows.Distance(d.Chunk, w.Center)).FirstOrDefault();
            if (!SelfTest.Check(landmark != null, "fidelity: fresh landmark destination exists")) yield break;
            destinations.Discover(landmark);
            int buildsBefore = Landmarks.Builds.TryGetValue(landmark.Tile, out int oldBuilds) ? oldBuilds : 0;
            Windows.Relocate(w, landmark.Arrival, landmark); yield return () => !Loading.Busy;
            w = group[0].Map.GetComponent<Window>(); w.AutoMove = false; Current.Game.CurrentMap = w.map;
            FidelityClimate(w, "landmark"); TravelInvariant("landmark", "fidelity");
            SelfTest.Check(ChunkStore.Current.BuiltLandmarks.Contains(landmark.Tile) && Landmarks.Builds.TryGetValue(landmark.Tile, out int built) && built == buildsBefore + 1,
                "fidelity: landmark built exactly once");
            if (SelfTest.Check(Landmarks.Reports.TryGetValue(landmark.Tile, out var report), "fidelity: landmark build reported"))
            {
                SelfTest.Check(report.Fresh.Count > 0 && report.Fresh.All(Landmarks.Generated), "fidelity: every fresh area chunk generated");
                SelfTest.Info("fidelity: landmark mutators=" + string.Join(",", report.Mutators.Select(m => m.defName)));
                SelfTest.Check(report.Mutators.Count > 0 && report.Hooks > 0 && report.Warnings == 0, "fidelity: landmark mutators ran without warnings");
                var area = Landmarks.Area(landmark.Tile);
                var cells = area.SelectMany(c => w.SlotRect(c.x, c.z).Cells).ToList();
                SelfTest.Info("fidelity: terrain histogram=" + string.Join(",", cells.GroupBy(c => c.GetTerrain(w.map).defName).OrderBy(g => g.Key).Select(g => g.Key + ":" + g.Count())));
                SelfTest.Info("fidelity: thing histogram=" + string.Join(",", w.map.listerThings.AllThings.Where(t => area.Any(c => Windows.Distance(c, Windows.Chunk(w, t)) == 0)).GroupBy(t => t.def.defName).OrderBy(g => g.Key).Select(g => g.Key + ":" + g.Count())));
                if (report.Mutators.Any(m => m.Worker is TileMutatorWorker_Lake))
                    SelfTest.Check(cells.Count(c => c.GetTerrain(w.map).IsWater) >= 500, "fidelity: lake area contains at least 500 water cells");
            }
            DebugViewSettings.drawFog = false;
            foreach (var wait in Screenshot("fidelity_landmark", w.SlotRect(landmark.Chunk.x, landmark.Chunk.z).CenterCell, 125)) yield return wait;
            DebugViewSettings.drawFog = true; Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var parentTiles = Find.Maps.Where(m => m.GetComponent<Window>().Initialized).ToDictionary(m => m.uniqueID, m => m.Tile.tileId);
            var loadedHashes = LoadedHashes(w.map); var storedHashes = StoreHashes(); int landmarkTile = landmark.Tile; var landmarkChunk = landmark.Chunk;
            int buildsSaved = Landmarks.Builds.TryGetValue(landmarkTile, out int saved) ? saved : 0;
            var game = Current.Game; GameDataSaveLoader.SaveGame("OpenWorld_fidelity_selftest"); GameDataSaveLoader.LoadGame("OpenWorld_fidelity_selftest");
            yield return () => Current.Game != game && Current.ProgramState == ProgramState.Playing && Find.CurrentMap?.GetComponent<Window>().Initialized == true;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; w = Windows.All.Single(); w.AutoMove = false; group = w.Group.Where(p => p.IsColonistPlayerControlled).ToList();
            SelfTest.Check(ChunkStore.Current.BuiltLandmarks.Contains(landmarkTile), "fidelity: built landmark survives save/load");
            SelfTest.Check(Find.Maps.Where(m => m.GetComponent<Window>().Initialized).All(m => parentTiles.TryGetValue(m.uniqueID, out int tile) && tile == m.Tile.tileId), "fidelity: parent tiles survive save/load");
            var reloadedHashes = LoadedHashes(w.map);
            var differingChunks = Windows.Addresses(w).Zip(loadedHashes.Zip(reloadedHashes), (chunk, hashes) => (chunk, hashes))
                .Where(pair => pair.hashes.First != pair.hashes.Second).Select(pair => pair.chunk).ToList();
            SelfTest.Check(loadedHashes.SequenceEqual(reloadedHashes), $"fidelity: loaded contents survive save/load (changed chunks: {string.Join(", ", differingChunks.Take(10))})");
            SelfTest.Check(storedHashes.SequenceEqual(StoreHashes()), "fidelity: stored contents survive save/load");
            foreach (var a in Windows.All) FidelityClimate(a, "loaded"); TravelInvariant("loaded", "fidelity");
            Windows.Relocate(w, landmarkChunk + new IntVec3(30, 0, 0)); yield return () => !Loading.Busy;
            w = group[0].Map.GetComponent<Window>(); w.AutoMove = false;
            SelfTest.Check(ChunkStore.Current.Snapshots.Any(s => Windows.Distance(new IntVec3(s.X, 0, s.Z), landmarkChunk) == 0), "fidelity: landmark chunk stored before refill");
            Windows.Relocate(w, landmarkChunk); yield return () => !Loading.Busy;
            w = group[0].Map.GetComponent<Window>(); w.AutoMove = false;
            SelfTest.Check(Landmarks.Builds.TryGetValue(landmarkTile, out int after) && after == buildsSaved, "fidelity: reloaded landmark refill does not build again");
            FidelityClimate(w, "refilled"); TravelInvariant("refilled", "fidelity");
            var springs = Landmarks.All.Keys.FirstOrDefault(tile => Find.WorldGrid[tile].Mutators.Any(m => m.Worker is TileMutatorWorker_HotSprings)
                && !ChunkStore.Current.BuiltLandmarks.Contains(tile.tileId) && Landmarks.Area(tile).All(c => !Landmarks.Generated(c)), PlanetTile.Invalid);
            if (springs.Valid)
            {
                Windows.Relocate(w, Destinations.Address(springs)); yield return () => !Loading.Busy;
                w = group[0].Map.GetComponent<Window>(); w.AutoMove = false;
                SelfTest.Check(Landmarks.Reports.TryGetValue(springs.tileId, out var hot) && hot.Warnings == 0 &&
                    hot.Mutators.Any(m => m.Worker is TileMutatorWorker_HotSprings), "fidelity: hot springs generated without rock noise errors");
            }
            int ticks = Find.TickManager.TicksGame; var timer = Stopwatch.StartNew();
            yield return Until(() => { KeepAlive(w.Group); return timer.Elapsed.TotalSeconds >= (SelfTest.NoPerf ? 1 : 10); });
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Info($"perf fidelity tps={(Find.TickManager.TicksGame - ticks) / timer.Elapsed.TotalSeconds:F1} msPerTick={Find.TickManager.MeanTickTime:F2} gcMB={GC.GetTotalMemory(false) / 1048576} privateMB={Process.GetCurrentProcess().PrivateMemorySize64 / 1048576}");
            SelfTest.Check(SelfTest.Errors == 0, $"fidelity: zero red errors ({SelfTest.Errors})"); CatchUp.Enabled = true;
        }
    }
}
