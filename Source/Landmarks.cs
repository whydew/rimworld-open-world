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
    public static class Landmarks
    {
        static readonly System.Reflection.FieldInfo workingData = AccessTools.Field(typeof(MapGenerator), "data");
        public sealed class Report
        {
            public List<IntVec3> Fresh;
            public List<TileMutatorDef> Mutators;
            public int Warnings, Hooks;
        }
        public static readonly Dictionary<int, Report> Reports = new Dictionary<int, Report>();
        public static readonly Dictionary<int, int> Builds = new Dictionary<int, int>();
        // Vanilla creates World.landmarks only in the Odyssey setup step; a new game without Odyssey has none.
        public static Dictionary<PlanetTile, Landmark> All => Find.World.landmarks?.landmarks ?? new Dictionary<PlanetTile, Landmark>();
        public static List<IntVec3> Area(PlanetTile tile)
        {
            var center = Destinations.Address(tile); var area = new List<IntVec3>();
            for (int z = -2; z <= 2; z++) for (int x = -2; x <= 2; x++) area.Add(center + new IntVec3(x, 0, z));
            return area;
        }
        public static bool Generated(IntVec3 c) =>
            ChunkStore.Current.HasSnapshot(c.x, c.z) ||
            Windows.All.Any(w => Windows.Addresses(w).Any(a => w.Owns(a.x, a.z) && Windows.Distance(a, c) == 0));
        public static IEnumerable<string> EnsureSteps(IntVec3 chunk)
        {
            if (GlobalGrid.Current.IsPolar(chunk.z)) yield break;
            foreach (var site in Find.WorldObjects.AllWorldObjects.OfType<MapParent>().Where(s => s is not Settlement &&
                s.Tile.Valid && s.Tile.Layer == Find.WorldGrid.Surface && !s.HasMap &&
                !ChunkStore.Current.Sites.Any(record => record.Id == s.ID) && Windows.Distance(chunk, Destinations.Address(s.Tile)) <= 2 &&
                s.ExtraGenStepDefs.Any()).ToList())
            {
                All.TryGetValue(site.Tile, out var landmark);
                foreach (var step in Build(site.Tile, landmark, site)) yield return step;
            }
            foreach (var pair in All.Where(p => p.Key.Layer == Find.WorldGrid.Surface &&
                !ChunkStore.Current.BuiltLandmarks.Contains(p.Key.tileId) && !GlobalGrid.Current.IsPolar(Destinations.Address(p.Key).z) &&
                Windows.Distance(chunk, Destinations.Address(p.Key)) <= 2).OrderBy(p => p.Key.tileId).ToList())
                foreach (var step in Build(pair.Key, pair.Value)) yield return step;
        }
        static IEnumerable<string> Build(PlanetTile tile, Landmark landmark, MapParent site = null)
        {
            var center = Destinations.Address(tile);
            var fresh = Area(tile).Where(c => !GlobalGrid.Current.IsPolar(c.z) && !Generated(c) &&
                !Settlements.Clearing(c.x, c.z, new CellRect(0, 0, 50, 50)).HasValue).ToList();
            // Site steps may place quest-owned things anywhere in the scratch area. Never lose
            // one to scratch disposal or overwrite a player chunk when only part of the area is fresh.
            if (site != null && fresh.Count != 25) yield break;
            var allowed = landmark == null ? new HashSet<TileMutatorDef>() : new HashSet<TileMutatorDef>(landmark.def.mutatorChances.Concat(landmark.def.comboLandmarkMutators).Select(m => m.mutator));
            var mutators = Find.WorldGrid[tile].Mutators.Where(allowed.Contains).OrderBy(m => m.genOrder).ToList();
            var report = new Report { Fresh = fresh, Mutators = mutators };
            if (landmark != null) Reports[tile.tileId] = report;
            var data = new Dictionary<string, object>();
            Window scratch = null;
            var parent = (MapParent)WorldObjectMaker.MakeWorldObject(DefDatabase<WorldObjectDef>.GetNamed("OpenWorld_Window"));
            parent.Tile = tile; parent.SetFaction(Faction.OfPlayer); Find.WorldObjects.Add(parent);
            int count = 0; double total = 0, worst = 0;
            void Run(string phase, Action action)
            {
                var timer = Stopwatch.StartNew(); var state = Current.ProgramState; var generating = MapGenerator.mapBeingGenerated; var outer = workingData.GetValue(null);
                Rand.PushState(Gen.HashCombineInt(Find.World.info.Seed, Gen.HashCombineInt(tile.tileId, count)));
                try
                {
                    Current.ProgramState = ProgramState.MapInitializing; MapGenerator.mapBeingGenerated = scratch?.map; workingData.SetValue(null, data);
                    action();
                }
                finally { workingData.SetValue(null, outer); MapGenerator.mapBeingGenerated = generating; Current.ProgramState = state; Rand.PopState(); }
                double ms = timer.Elapsed.TotalMilliseconds; total += ms; worst = Math.Max(worst, ms); count++;
                if (ms > 75) Log.Message($"[OWTEST] perf landmarkStep phase={phase} ms={ms:F1}");
            }
            IEnumerable<string> Hook(string phase, Action<TileMutatorWorker, Map> hook)
            {
                foreach (var mutator in mutators)
                {
                    Run(phase + ":" + mutator.defName, () =>
                    {
                        try { if (mutator.Worker != null) { hook(mutator.Worker, scratch.map); report.Hooks++; } }
                        catch (Exception e) { report.Warnings++; Log.Warning($"[OpenWorld] landmark {tile} {phase}:{mutator.defName}: {e}"); }
                    });
                    yield return phase + ":" + mutator.defName;
                }
            }
            try
            {
                using (var creation = WindowCreation.Steps(parent, center, 5, true, w => scratch = w, landmarkScratch: true).GetEnumerator())
                    while (true)
                    {
                        bool more = false; Run("create", () => more = creation.MoveNext());
                        if (!more) break;
                        yield return "create";
                    }
                Run("grids", () =>
                {
                    data["Elevation"] = new MapGenFloatGrid(scratch.map); data["Fertility"] = new MapGenFloatGrid(scratch.map);
                    data["Caves"] = new MapGenFloatGrid(scratch.map); data["UsedRects"] = new List<CellRect>();
                }); yield return "grids";
                var generator = new ChunkGenerator(GlobalGrid.Current);
                foreach (var c in Area(tile))
                {
                    Run("sample", () =>
                    {
                        foreach (var cell in scratch.SlotRect(c.x, c.z))
                        {
                            var global = scratch.GlobalCell(cell);
                            MapGenerator.Elevation[cell] = generator.Elevation(global.x, global.z);
                            MapGenerator.Fertility[cell] = generator.Fertility(global.x, global.z);
                        }
                    }); yield return "sample";
                }
                foreach (var step in Hook("Init", (m, map) => m.Init(map))) yield return step;
                foreach (var step in Hook("GeneratePostElevationFertility", (m, map) => m.GeneratePostElevationFertility(map))) yield return step;
                foreach (var c in fresh)
                {
                    Run("terrain", () => generator.Generate(scratch.map, c.x, c.z, scratch.SlotRect(c.x, c.z), landmarkTerrain: true)); yield return "terrain";
                }
                foreach (var step in Hook("GeneratePostTerrain", (m, map) =>
                {
                    if (m is not TileMutatorWorker_HotSprings) { m.GeneratePostTerrain(map); return; }
                    // The spring's rim uses vanilla RockDefAt. Scope the global
                    // noise table to this scratch map, never across a yield.
                    var previous = RockNoises.rockNoises;
                    try { RockNoises.Init(map); m.GeneratePostTerrain(map); }
                    finally { RockNoises.rockNoises = previous; }
                })) yield return step;
                foreach (var c in fresh)
                {
                    Run("things", () => generator.Generate(scratch.map, c.x, c.z, scratch.SlotRect(c.x, c.z), landmarkThings: true)); yield return "things";
                }
                foreach (var step in Hook("GenerateCriticalStructures", (m, map) => m.GenerateCriticalStructures(map))) yield return step;
                foreach (var step in Hook("GenerateNonCriticalStructures", (m, map) => m.GenerateNonCriticalStructures(map))) yield return step;
                foreach (var step in Hook("GeneratePostFog", (m, map) => m.GeneratePostFog(map))) yield return step;
                SiteRecord record = null;
                if (site != null)
                {
                    Run("site", () => record = SiteRecord.Generate(site, scratch.map));
                    yield return "site";
                }
                var extra = mutators.SelectMany(m => m.extraGenSteps).Select(d => d.defName).Distinct().ToList();
                if (extra.Count > 0) Log.Message($"[OpenWorld] landmark {tile} skipped extraGenSteps={string.Join(",", extra)}");
                foreach (var c in fresh)
                {
                    Run("store", () =>
                    {
                        // Ruin layouts scatter rubble under their own walls; loading would wipe it, so the snapshot must not hold it.
                        Patch_LayoutFilth.WipeBuriedFilth(scratch.map, scratch.SlotRect(c.x, c.z).Cells);
                        var snapshot = ChunkSnapshot.Capture(scratch.map, scratch.SlotRect(c.x, c.z).Cells);
                        ChunkSnapshot.UnloadMany(scratch.map, new[] { snapshot }); ChunkStore.Current.Put(c.x, c.z, snapshot);
                    }); yield return "store";
                }
                // Deinit normally passes leftover pawns to the world; discard scratch-only spawns first.
                foreach (var pawn in scratch.map.mapPawns.AllPawns.ToList())
                {
                    Run("discardPawn", () => pawn.Destroy(DestroyMode.Vanish)); yield return "discardPawn";
                }
                using (var release = WindowMeshes.Release(scratch.map).GetEnumerator())
                    while (true)
                    {
                        bool more = false; Run("release", () => more = release.MoveNext());
                        if (!more) break;
                        yield return "release";
                    }
                Run("dispose", () => { Current.Game.DeinitAndRemoveMap(scratch.map, false); WindowCreation.Forget(scratch.map); scratch = null; }); yield return "dispose";
                if (!parent.Destroyed) parent.Destroy();
                if (record != null) ChunkStore.Current.Sites.Add(record);
                if (landmark == null) yield break;
                ChunkStore.Current.BuiltLandmarks.Add(tile.tileId); Builds[tile.tileId] = Builds.TryGetValue(tile.tileId, out int builds) ? builds + 1 : 1;
                Log.Message($"[OWTEST] landmark tile={tile.tileId} name={landmark.name} def={landmark.def.defName} chunk={center.x},{center.z} fresh={fresh.Count} mutators={string.Join(",", mutators.Select(m => m.defName))} hooks={report.Hooks} warnings={report.Warnings} steps={count} worstStepMs={worst:F1} totalMs={total:F1}");
            }
            finally
            {
                foreach (var disposable in data.Values.OfType<IDisposable>().Distinct()) disposable.Dispose();
                var remaining = scratch?.map ?? parent.Map;
                if (remaining != null && Find.Maps.Contains(remaining)) { Current.Game.DeinitAndRemoveMap(remaining, false); WindowCreation.Forget(remaining); }
                if (!parent.Destroyed) parent.Destroy();
            }
        }
    }
}
