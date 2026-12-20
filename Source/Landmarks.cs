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
        static IEnumerable<MapParent> PendingSites() => Find.WorldObjects.AllWorldObjects.OfType<MapParent>().Where(s => s is not Settlement &&
            s.Tile.Valid && s.Tile.Layer == Find.WorldGrid.Surface && !s.HasMap &&
            !ChunkStore.Current.Sites.Any(record => record.Id == s.ID) && s.ExtraGenStepDefs.Any());
        static bool Fresh(IntVec3 c, Func<IntVec3, bool> generated) => !GlobalGrid.Current.IsPolar(c.z) && !generated(c) &&
            !Settlements.Clearing(c.x, c.z, new CellRect(0, 0, 50, 50)).HasValue;
        // Build skips a site unless its whole area is fresh. Accept a site tile only if its area is fresh now
        // and not claimed by another unbuilt site or landmark (a landmark on the same tile is built with the site).
        public static Predicate<PlanetTile> SiteAreaFree()
        {
            int circumference = GlobalGrid.Current.CircumferenceChunks;
            IntVec3 Key(IntVec3 c) => new IntVec3(GlobalGrid.Mod(c.x, circumference), 0, c.z);
            var owned = new HashSet<IntVec3>(Windows.All.SelectMany(w => Windows.Addresses(w).Where(a => w.Owns(a.x, a.z))).Select(Key));
            var claims = new Dictionary<IntVec3, int>();
            void Claim(PlanetTile tile)
            {
                foreach (var c in Area(tile)) claims[Key(c)] = claims.TryGetValue(Key(c), out int other) && other != tile.tileId ? -1 : tile.tileId;
            }
            foreach (var site in PendingSites()) Claim(site.Tile);
            foreach (var tile in All.Keys.Where(t => t.Layer == Find.WorldGrid.Surface && !ChunkStore.Current.BuiltLandmarks.Contains(t.tileId))) Claim(tile);
            bool Generated(IntVec3 c) => ChunkStore.Current.HasSnapshot(c.x, c.z) || owned.Contains(Key(c));
            return tile => tile.Layer != Find.WorldGrid.Surface || Area(tile).All(c => Fresh(c, Generated) &&
                (!claims.TryGetValue(Key(c), out int owner) || owner == tile.tileId));
        }
        public static IEnumerable<string> EnsureSteps(IntVec3 chunk)
        {
            if (GlobalGrid.Current.IsPolar(chunk.z)) yield break;
            foreach (var site in PendingSites().Where(s => Windows.Distance(chunk, Destinations.Address(s.Tile)) <= 2).ToList())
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
            var fresh = Area(tile).Where(c => Fresh(c, Generated)).ToList();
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
                if (ms > 75) Perf.TestLog.Trace($"[OWTEST] perf landmarkStep phase={phase} ms={ms:F1}");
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
                Perf.TestLog.Trace($"[OWTEST] landmark tile={tile.tileId} name={landmark.name} def={landmark.def.defName} chunk={center.x},{center.z} fresh={fresh.Count} mutators={string.Join(",", mutators.Select(m => m.defName))} hooks={report.Hooks} warnings={report.Warnings} steps={count} worstStepMs={worst:F1} totalMs={total:F1}");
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
    // Vanilla picks quest site tiles here (QuestNode_GetSiteTile and the site quest roots).
    [HarmonyPatch(typeof(TileFinder), nameof(TileFinder.TryFindNewSiteTile), new[] { typeof(PlanetTile), typeof(PlanetTile), typeof(int), typeof(int),
        typeof(bool), typeof(List<LandmarkDef>), typeof(float), typeof(bool), typeof(TileFinderMode), typeof(bool), typeof(bool), typeof(PlanetLayer),
        typeof(Predicate<PlanetTile>) }, new[] { ArgumentType.Out, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal,
        ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal })]
    static class Patch_SiteTileFresh
    {
        static void Prefix(ref Predicate<PlanetTile> validator)
        {
            if (Find.World == null) return;
            var inner = validator; var free = Landmarks.SiteAreaFree();
            validator = tile => (inner == null || inner(tile)) && free(tile);
        }
    }
    // Work sites flood-fill their own candidate tiles instead of using the site tile finder.
    [HarmonyPatch(typeof(RimWorld.QuestGen.QuestNode_Root_WorkSite), nameof(RimWorld.QuestGen.QuestNode_Root_WorkSite.PotentialSiteTiles))]
    static class Patch_WorkSiteTileFresh
    {
        static void Postfix(List<PlanetTile> __result)
        {
            if (Find.World == null) return;
            var free = Landmarks.SiteAreaFree(); __result.RemoveAll(tile => !free(tile));
        }
    }
    // Odyssey site quests pick at random from a FastTileFinder query; re-pick from that query's results.
    [HarmonyPatch(typeof(RimWorld.QuestGen.QuestNode_Root_Site), "TryFindSiteTile")]
    static class Patch_RootSiteTileFresh
    {
        static readonly AccessTools.FieldRef<FastTileFinder, List<PlanetTile>> results = AccessTools.FieldRefAccess<FastTileFinder, List<PlanetTile>>("tmpOutputResults");
        static void Postfix(ref bool __result, ref PlanetTile tile)
        {
            if (!__result || Find.World == null) return;
            var free = Landmarks.SiteAreaFree();
            if (free(tile)) return;
            __result = results(tile.Layer.FastTileFinder).Where(t => free(t)).TryRandomElement(out tile);
            if (!__result) tile = PlanetTile.Invalid;
        }
    }
    // Spawn parts persist the site, not the original finder constraints. Only the offered tile is known
    // to satisfy them. Expire before PreQuestAccept can charge costs or initiate other quest parts.
    [HarmonyPatch(typeof(Quest), nameof(Quest.Accept))]
    static class Patch_AcceptSiteOffer
    {
        internal static bool Blocked(QuestPart_SpawnWorldObject part)
        {
            if (part.worldObject is not Site site || !site.ExtraGenStepDefs.Any()) return false;
            var tile = site.Tile;
            return !tile.Valid || (tile.Layer == Find.WorldGrid.Surface &&
                (Find.WorldObjects.AnyWorldObjectAt(tile) || !Landmarks.SiteAreaFree()(tile)));
        }

        static bool Prefix(Quest __instance)
        {
            if (__instance.State != QuestState.NotYetAccepted ||
                !__instance.PartsListForReading.OfType<QuestPart_SpawnWorldObject>().Any(p =>
                    p.inSignal == __instance.InitiateSignal && Blocked(p))) return true;
            __instance.acceptanceExpireTick = Find.TickManager.TicksGame;
            __instance.CleanupQuestParts();
            return false;
        }
    }

    // Later signals can race exploration or another spawn. Never enter vanilla's occupied-tile fallback.
    [HarmonyPatch(typeof(QuestPart_SpawnWorldObject), nameof(QuestPart_SpawnWorldObject.Notify_QuestSignalReceived))]
    static class Patch_SpawnSiteTileFresh
    {
        static bool Prefix(QuestPart_SpawnWorldObject __instance, Signal signal, bool ___spawned)
        {
            if (signal.tag != __instance.inSignal || ___spawned || !Patch_AcceptSiteOffer.Blocked(__instance)) return true;
            if (__instance.quest is { Historical: false } quest) quest.End(QuestEndOutcome.Unknown, sendLetter: false);
            return false;
        }
    }
}
