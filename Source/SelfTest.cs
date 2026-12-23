using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using OpenWorld.Perf;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    /// <summary>
    /// In-game self-test, active only with <c>-quicktest -openWorldSelfTest=&lt;mode&gt;</c> (optional
    /// <c>-openWorldSize=N</c>, default 750). Logs <c>[OWTEST]</c> lines and owtest_*.png screenshots, then quits.
    /// </summary>
    public static class SelfTest
    {
        public const string Tag = "[OWTEST]";
        public static readonly string Mode = GenCommandLine.TryGetCommandLineArg("openWorldSelfTest", out var m) ? m : null;
        public static readonly bool Enabled = Mode != null;
        public static readonly bool NoPerf = GenCommandLine.CommandLineArgPassed("openWorldNoPerf");
        public static readonly int Size = GenCommandLine.TryGetCommandLineArg("openWorldSize", out var s) && int.TryParse(s, out int n) ? n : 750;
        public static int Passed, Failed, Errors;
        public static volatile bool PatchesReady;
        public static double MapGenSeconds;
        static StreamWriter logWriter;
        static readonly object logLock = new object();

        public static void InitLog(Harmony harmony)
        {
            if (Mode == "expedition") ExpeditionMetrics.Install(harmony);
            if (Mode == "ui") harmony.Patch(AccessTools.Method(typeof(UI), nameof(UI.MouseMapPosition)),
                postfix: new HarmonyMethod(typeof(SelfTestScripts), nameof(SelfTestScripts.AreaMousePostfix)));
            if (Mode == "player") SelfTestPlayer.Install(harmony);
            if (Mode is "mphost" or "mpclient" or "mplate" or "mfhost" or "mfclient" or "mpasync" or "mpwatch") MpTrace.Install(harmony);
            if (!GenCommandLine.TryGetCommandLineArg("openWorldLog", out string path) || string.IsNullOrWhiteSpace(path)) return;
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                logWriter = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
                var write = AccessTools.Method("Waylith.Logging.FileLog:Write");
                if (write != null) harmony.Patch(write, postfix: new HarmonyMethod(typeof(SelfTest), nameof(WriteLogPostfix)));
                AppDomain.CurrentDomain.ProcessExit += (_, _) => { lock (logLock) { logWriter?.Flush(); logWriter?.Dispose(); logWriter = null; } };
            }
            catch (Exception ex) { Log.Warning($"[OWTEST] failed to open -openWorldLog={path}: {ex.Message}"); }
        }

        static void WriteLogPostfix(int __0, string __1, string __2, string __3)
        {
            string lvl = __0 switch { 0 => "TRACE", 1 => "DEBUG", 2 => " INFO", 3 => " WARN", 4 => "ERROR", 5 => " CRIT", _ => "     " };
            string cat = string.IsNullOrEmpty(__1) ? " " : $" [{__1}] ";
            lock (logLock)
            {
                if (logWriter == null) return;
                logWriter.Write($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {lvl}{cat}{__2 ?? string.Empty}\n{__3}");
            }
        }

        public static bool Check(bool ok, string what)
        {
            if (ok) Passed++; else Failed++;
            Log.Message($"{Tag} {(ok ? "PASS" : "FAIL")}: {what}");
            return ok;
        }

        public static void Info(string what) => Log.Message($"{Tag} INFO: {what}");
        /// <summary>A frame/step time budget: a failure in -openWorldNoPerf runs (parallel instances share the CPU) and in the
        /// hidden soak (shares the CPU with whatever else runs) is only reported.</summary>
        public static bool CheckTiming(bool ok, string what)
        {
            if (ok || !(NoPerf || Mode is "soak" or "year")) return Check(ok, what);
            Info("timing over budget (not failed under -NoPerf or soak): " + what); return true;
        }
    }

    [HarmonyPatch(typeof(Root_Play), nameof(Root_Play.SetupForQuickTestPlay))]
    public static class Patch_QuickTestMapSize
    {
        public static bool Prefix()
        {
            if (!SelfTest.Enabled) return true;
            QuickStart.Setup(SelfTest.Mode == "expedition" ? SelfTestScripts.SelectExpedition : null);
            return false;
        }
    }

    /// <summary>No raids or other incidents during a self-test: they kill the walkers and add noise to perf numbers.
    /// The soak plays a quadrum, so it keeps the storyteller.</summary>
    [HarmonyPatch(typeof(Storyteller), nameof(Storyteller.StorytellerTick))]
    public static class Patch_NoIncidentsInSelfTest
    {
        public static bool Prefix() => !SelfTest.Enabled || SelfTest.Mode is "soak" or "year" or "exitreplay";
    }

    [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateMap))]
    public static class Patch_TimeMapGen
    {
        public static void Prefix(out Stopwatch __state) => __state = Stopwatch.StartNew();
        public static void Postfix(Stopwatch __state) => SelfTest.MapGenSeconds = __state.Elapsed.TotalSeconds;
    }

    [HarmonyPatch(typeof(Log), nameof(Log.Error), typeof(string))]
    public static class Patch_CountErrors
    {
        public static void Prefix() => SelfTest.Errors++;
    }

    [HarmonyPatch(typeof(Root), nameof(Root.Update))]
    public static class SelfTestRunner
    {
        static IEnumerator<Func<bool>> script;
        static Func<bool> waiting;
        static float waitStart;
        static bool finished, summarizing;
        static IntVec3[] savedCells;
        static List<string> expeditionSnapshots;
        const float TimeoutSeconds = 2400f; // a dense-forest window walks ~1 chunk per 90 s of real time

        public static void Postfix()
        {
            PerfProbe.OnFrame();
            if (!SelfTest.Enabled || finished || !SelfTest.PatchesReady) return;
            if (script == null)
            {
                SelfTest.Info($"starting mode '{SelfTest.Mode}' size={SelfTest.Size}");
                PatchBindings.Check(GenCommandLine.TryGetCommandLineArg("openWorldLog", out _));
                SelfTest.Info("packages=" + string.Join(",", LoadedModManager.RunningModsListForReading.Select(m => m.PackageIdPlayerFacing)));
                script = (SelfTest.Mode switch
                {
                    "seam" => SelfTestScripts.Seam(),
                    "gen" => SelfTestScripts.Gen(),
                    "features" => SelfTestScripts.Features(),
                    "player" => SelfTestPlayer.Run(),
                    "psvehicle" => SelfTestPlayer.Run(),
                    "handoverdefeat" => SelfTestScripts.HandoverDefeat(),
                    "mechonly" => SelfTestScripts.MechOnly(),
                    "windows" => SelfTestScripts.ManyWindows(),
                    "travel" => SelfTestScripts.Travel(),
                    "trade" => SelfTestScripts.Trade(),
                    "defeat" => SelfTestScripts.Defeat(),
                    "pocket" => SelfTestScripts.Pocket(),
                    "ui" => SelfTestScripts.Ui(),
                    "fidelity" => SelfTestScripts.Fidelity(),
                    "site" => SelfTestScripts.SiteQuest(),
                    "complex" => SelfTestScripts.Complex(),
                    "loader" => SelfTestScripts.Loader(),
                    "chunks" => SelfTestScripts.Chunks(),
                    "stream" => SelfTestScripts.Stream(),
                    "recycle" => SelfTestScripts.RecyclePerf(),
                    "catchup" => SelfTestScripts.Catchup(),
                    "away" => SelfTestScripts.Away(),
                    "raid" => SelfTestScripts.Raid(),
                    "droppods" => SelfTestScripts.DropPods(),
                    "caravan" => SelfTestScripts.Caravan(),
                    "expedition" => SelfTestScripts.Expedition(),
                    "exitreplay" => SelfTestScripts.ExitReplay(),
                    "autosave" => SelfTestScripts.Autosave(),
                    "walkreplay" => SelfTestScripts.WalkReplay(),
                    "commitment" => SelfTestScripts.Commitment(),
                    "legacysave" => SelfTestScripts.LegacySave(),
                    "vanillasave" => SelfTestScripts.VanillaSave(),
                    "vehicles" => SelfTestScripts.Vehicles(),
                    "vehicleorders" => SelfTestScripts.VehicleOrdersAcrossEdges(),
                    "mappreview" => SelfTestScripts.MapPreview(),
                    "gravship" => SelfTestScripts.Gravship(),
                    "endgame" => SelfTestScripts.Endgame(),
                    "flood" => SelfTestScripts.Flood(),
                    "soak" => SelfTestScripts.Soak(),
                    "year" => SelfTestScripts.Soak(24),
                    "splitcheck" => SelfTestScripts.Soak(1, splitOnly: true),
                    "lap" => SelfTestScripts.Lap(),
                    "edgebuild" => SelfTestScripts.EdgeBuild(),
                    "mphost" => SelfTestScripts.MpHost(),
                    "mpclient" => SelfTestScripts.MpClient(),
                    "mplate" => SelfTestScripts.MpLate(),
                    "mfhost" => SelfTestScripts.MfHost(),
                    "mfclient" => SelfTestScripts.MfClient(),
                    "mpasync" => SelfTestScripts.MpAsync(),
                    "mpwatch" => SelfTestScripts.MpWatch(),
                    _ => SelfTestScripts.Unknown(),
                }).GetEnumerator();
            }
            // -ExtraMods compatibility runs: World Domination 2 greets every fresh profile with a pausing changelog popup.
            if (Current.ProgramState == ProgramState.Playing)
                foreach (var popup in Find.WindowStack.Windows.Where(w => w.GetType().Name == "Dialog_WD_UpdatePopup").ToList()) popup.Close(false);
            try
            {
                if (waiting != null)
                {
                    if (Time.realtimeSinceStartup - waitStart > TimeoutSeconds)
                    {
                        SelfTest.Check(false, "step timed out");
                        Finish();
                        return;
                    }
                    if (LongEventHandler.ShouldWaitForEvent || !waiting()) return;
                    waiting = null;
                }
                PerfProbe.ScriptWork();
                if (!script.MoveNext())
                {
                    if (!summarizing && Current.ProgramState == ProgramState.Playing)
                    {
                        summarizing = true;
                        script.Dispose();
                        Patch_ReleaseRemovedMap.ReportLeaks(); // after the test script (and its locals) is released
                        if (SelfTest.NoPerf)
                        {
                            SelfTest.Info("perf summary skipped (-openWorldNoPerf)");
                            Finish();
                            return;
                        }
                        // A recycle while the summary samples TPS stores chunks, so record the store only when it saves.
                        PerfProbe.BeforeSave = () =>
                        {
                            if (SelfTest.Mode == "recycle") savedCells = ChunkStore.Current.Snapshots.SelectMany(s => s.Cells).ToArray();
                            if (SelfTest.Mode == "expedition") expeditionSnapshots = SelfTestScripts.StoreHashes();
                        };
                        script = PerfProbe.Summary(SelfTest.Mode).GetEnumerator();
                        return;
                    }
                    if (SelfTest.Mode == "expedition")
                    {
                        SelfTest.Check(expeditionSnapshots.Count > 0 && expeditionSnapshots.SequenceEqual(SelfTestScripts.StoreHashes()),
                            "expedition: stored chunk contents survive save/load");
                        var store = ChunkStore.Current;
                        int snapCount = store.Snapshots.Count, frozenCount = store.FrozenTiles.Count;
                        double beforeClearMB = GC.GetTotalMemory(true) / 1048576d;
                        store.Snapshots.Clear();
                        double afterSnapsMB = GC.GetTotalMemory(true) / 1048576d;
                        store.FrozenTiles.Clear();
                        double afterFrozenMB = GC.GetTotalMemory(true) / 1048576d;
                        SelfTest.Info(FormattableString.Invariant($"perf storeHeap snapshots={snapCount} frozen={frozenCount} beforeMB={beforeClearMB:F1} afterSnapshotsMB={afterSnapsMB:F1} afterFrozenMB={afterFrozenMB:F1} snapshotMB={beforeClearMB - afterSnapsMB:F1} perChunkMB={(snapCount > 0 ? (beforeClearMB - afterSnapsMB) / snapCount : 0):F3} frozenMB={afterSnapsMB - afterFrozenMB:F1}"));
                    }
                    if (SelfTest.Mode == "recycle")
                    {
                        var w = Find.CurrentMap.GetComponent<Window>();
                        SelfTest.Check(w.Size == SelfTest.Size && savedCells.Length > 0 &&
                            savedCells.SequenceEqual(ChunkStore.Current.Snapshots.SelectMany(s => s.Cells)),
                            "recycle: window width and stored cell coordinates survive reload");
                    }
                    Finish();
                    return;
                }
                waiting = script.Current;
                waitStart = Time.realtimeSinceStartup;
            }
            catch (Exception ex)
            {
                SelfTest.Check(false, "exception: " + ex);
                Finish();
            }
        }

        static void Finish()
        {
            finished = true;
            Log.Message($"{SelfTest.Tag} DONE mode={SelfTest.Mode} size={SelfTest.Size} passed={SelfTest.Passed} failed={SelfTest.Failed} errors={SelfTest.Errors}");
            LongEventHandler.ExecuteWhenFinished(() => LongEventHandler.QueueLongEvent(Root.Shutdown, "Shutdown", false, null));
        }
    }

    public static partial class SelfTestScripts
    {
        public static IEnumerable<Func<bool>> Gen()
        {
            foreach (var w in WaitForGame()) yield return w;
            var map = Find.CurrentMap;
            var window = map.GetComponent<Window>();
            if (!SelfTest.Check(window.Initialized && map.Size.x == SelfTest.Size && map.Size.z == SelfTest.Size,
                $"gen: quicktest used the {SelfTest.Size}x{SelfTest.Size} OpenWorld start generator")) yield break;
            var grid = GlobalGrid.Current;
            var generator = window.Generator;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var ore = StartingMineables.Census(map, StartingMineables.Area(window));
            SelfTest.Check(ore.Count > 0 && ore.All(o => o.Value >= StartingMineables.Required(o.Key)),
                "gen: start area has the minimum of every ore: " + string.Join(" ", ore.Select(o => $"{o.Key.defName}={o.Value}/{StartingMineables.Required(o.Key)}")));
            // Each cell's tile as the generator picks it (warped near tile borders). Settlement chunks get no wild plants in their base area.
            PlantCensus.Log(map, "openworld", Enumerable.Range(0, window.Slots * window.Slots)
                .Select(i => (x: window.ChunkX[i], z: window.ChunkZ[i], rect: window.SlotRect(window.ChunkX[i], window.ChunkZ[i])))
                .Where(c => Settlements.Clearing(c.x, c.z, c.rect) == null)
                .Select(c => (c.rect, (Func<IntVec3, int>)(cell =>
                {
                    var at = generator.Warped(GlobalGrid.Mod(c.x, grid.CircumferenceChunks) * 50 + cell.x - c.rect.minX, c.z * 50 + cell.z - c.rect.minZ);
                    return grid.TileAtCell(at.x, at.y);
                }))));
            SelfTest.Check(Cylinder.On(map) && window.ChunkX.Count == window.Slots * window.Slots && window.ChunkZ.Count == window.Slots * window.Slots,
                $"gen: torus enabled and all {window.Slots * window.Slots} slot owners recorded");
            foreach (int offset in new[] { 0, 3, 7, 14 })
            {
                int x = window.OriginX + offset, z = window.OriginZ + offset;
                int tile = grid.TileAtChunk(x, z);
                var biome = Find.WorldGrid[tile].PrimaryBiome;
                SelfTest.Check(tile >= 0 && tile < Find.WorldGrid.TilesCount && biome != null,
                    $"gen: chunk ({x},{z}) -> tile {tile} -> biome {biome?.defName}");
                var center = grid.CellOfTile(tile);
                SelfTest.Check(grid.TileAtCell(center.x, center.y) == tile, $"gen: tile {tile} centre round-trips through lat/long");
            }
            SelfTest.Check(grid.TileAtChunk(0, window.OriginZ) == grid.TileAtChunk(grid.CircumferenceChunks, window.OriginZ),
                $"gen: cx wraps at circumference {grid.CircumferenceChunks}");
            SelfTest.Check(grid.IsPolar(-1) && grid.IsPolar(grid.LatitudeChunks) && !grid.IsPolar(grid.LatitudeChunks / 2),
                $"gen: pole rows outside [{grid.SouthPoleRow},{grid.NorthPoleRow}] are impassable");

            IntVec3 tileBorder = window.StartCell, biomeBorder = window.StartCell;
            bool foundBorder = false, foundBiomeBorder = false;
            for (int index = 0; index < window.Slots * window.Slots; index++)
            {
                int cx = window.ChunkX[index], cz = window.ChunkZ[index];
                var rect = window.SlotRect(cx, cz);
                var dominant = rect.Cells.GroupBy(c => c.GetTerrain(map)).OrderByDescending(g => g.Count()).First().Key;
                var key = new IntVec3(cx, 0, cz);
                if (generator.AllowedTerrains.TryGetValue(key, out var palette)) SelfTest.Check(palette.Contains(dominant),
                    $"gen: slot ({index % window.Slots},{index / window.Slots}) chunk ({cx},{cz}) dominant {dominant.defName} is in sampled biome terrain/rock/road palette");
                else SelfTest.Check(ChunkStore.Current.BuiltLandmarks.Any(t => Landmarks.Area(t).Any(c => Windows.Distance(c, key) == 0)),
                    $"gen: chunk ({cx},{cz}) restored from a built landmark area");
                // Look near the centre, so the close-up isn't dominated by the wrap edge. Keep the border cell nearest the start.
                if (Math.Abs(cx - (window.Center.x)) <= 4 && Math.Abs(cz - (window.Center.z)) <= 4)
                    foreach (var c in rect)
                    {
                        int gx = cx * 50 + c.x - rect.minX, gz = cz * 50 + c.z - rect.minZ;
                        int here = grid.TileAtCell(gx, gz), east = grid.TileAtCell(gx + 1, gz), north = grid.TileAtCell(gx, gz + 1);
                        if ((here != east || here != north) &&
                            (!foundBorder || TorusDistSq(c, window.StartCell) < TorusDistSq(tileBorder, window.StartCell)))
                        { tileBorder = c; foundBorder = true; }
                        var biome = Find.WorldGrid[here].PrimaryBiome;
                        if ((Find.WorldGrid[east].PrimaryBiome != biome || Find.WorldGrid[north].PrimaryBiome != biome) &&
                            (!foundBiomeBorder || TorusDistSq(c, window.StartCell) < TorusDistSq(biomeBorder, window.StartCell)))
                        { biomeBorder = c; foundBiomeBorder = true; }
                    }
            }
            SelfTest.Check(foundBorder, "gen: window contains a tile border for the close-up screenshot");

            double elevationBorder = 0, elevationInside = 0, fertilityBorder = 0, fertilityInside = 0;
            int borders = 0, inside = 0;
            for (int x = window.OriginX * 50; x < (window.OriginX + window.Slots) * 50 - 1; x++)
                for (int z = window.OriginZ * 50; z < (window.OriginZ + window.Slots) * 50 - 1; z += 5)
                {
                    Measure(x, z, x + 1, z, GlobalGrid.Mod(x + 1, 50) == 0);
                    if (GlobalGrid.Mod(z, 50) == 0) Measure(x, z - 1, x, z, true);
                    else Measure(x, z, x, z + 1, false);
                }
            void Measure(int x, int z, int nx, int nz, bool border)
            {
                double e = Math.Abs(generator.Elevation(x, z) - generator.Elevation(nx, nz));
                double f = Math.Abs(generator.Fertility(x, z) - generator.Fertility(nx, nz));
                if (border) { elevationBorder += e; fertilityBorder += f; borders++; }
                else { elevationInside += e; fertilityInside += f; inside++; }
            }
            elevationBorder /= Math.Max(1, borders); fertilityBorder /= Math.Max(1, borders);
            elevationInside /= Math.Max(1, inside); fertilityInside /= Math.Max(1, inside);
            SelfTest.Check(elevationBorder <= elevationInside * 1.25 + 0.001 && fertilityBorder <= fertilityInside * 1.25 + 0.001,
                $"gen: continuous fields border/inside mean abs delta elevation={elevationBorder:F5}/{elevationInside:F5} fertility={fertilityBorder:F5}/{fertilityInside:F5} (25% sampling tolerance + .001)");
            SelfTest.Check(Math.Abs(generator.Elevation(0, 1000) - generator.Elevation(grid.CircumferenceCells, 1000)) < 0.00001f &&
                Math.Abs(generator.Fertility(0, 1000) - generator.Fertility(grid.CircumferenceCells, 1000)) < 0.00001f,
                "gen: elevation and fertility also join at planetary longitude wrap");

            // Reuse a plain non-central, non-edge slot; landmark snapshots are verified by fidelity.
            var address = new IntVec3(window.OriginX + 2, 0, window.OriginZ + 2);
            if (!generator.InitialHashes.ContainsKey(address))
                address = generator.InitialHashes.Keys.First(c => c.x >= window.OriginX + 2 && c.x <= window.OriginX + window.Slots - 3 &&
                    c.z >= window.OriginZ + 2 && c.z <= window.OriginZ + window.Slots - 3 && Windows.Distance(c, window.Center) > 1);
            int testX = address.x, testZ = address.z;
            var scratch = window.SlotRect(testX, testZ);
            ulong first = generator.InitialHashes[address];
            // Steam geysers can't be destroyed, only despawned.
            void ClearScratch() { foreach (var c in scratch) foreach (var t in c.GetThingList(map).ToList()) if (t.Spawned && scratch.Contains(t.Position)) { if (t.def.destroyable) t.Destroy(DestroyMode.Vanish); else t.DeSpawn(); } }
            ClearScratch();
            generator.Generate(map, testX, testZ, scratch);
            SelfTest.Check(first == ChunkGenerator.ContentHash(map, scratch), $"gen: deterministic terrain/roof/thing-def+relative-position hash {first:X16}");
            // Exercise polar content too, then restore the scratch slot for the overview and idle run.
            ClearScratch();
            generator.Generate(map, testX, grid.LatitudeChunks + 1, scratch);
            SelfTest.Check(scratch.Cells.All(c => c.GetTerrain(map) == TerrainDefOf.Ice && c.GetRoof(map) == RoofDefOf.RoofRockThick &&
                c.GetEdifice(map)?.def.IsNonResourceNaturalRock == true && !c.Standable(map)), "gen: past-pole chunk is solid rock, thick roof and ice");
            // River seams: check river junctions and coastal river mouths for unintended landbridges or ocean sandbars.
            {
                var worldGrid = Find.WorldGrid;
                float halfC = grid.CircumferenceCells * 0.5f;
                int junctions = 0, mouths = 0, seamGaps = 0, mouthBars = 0;
                string firstGap = null, firstMouthBar = null;
                void CheckChunkRiver(int cx, int cz, List<(int lo, int hi, float half)> riverLinks, bool checkOceanBank)
                {
                    if (grid.IsPolar(cz) || Settlements.Clearing(cx, cz, scratch).HasValue) return;
                    ClearScratch();
                    generator.Generate(map, cx, cz, scratch);
                    int x0 = GlobalGrid.Mod(cx, grid.CircumferenceChunks) * GlobalGrid.ChunkSize, z0 = cz * GlobalGrid.ChunkSize;
                    foreach (var c in scratch)
                    {
                        int gx = x0 + c.x - scratch.minX, gz = z0 + c.z - scratch.minZ;
                        bool insideRiver = false;
                        foreach (var (lo, hi, half) in riverLinks)
                            if (generator.RiverDistance(lo, hi, gx, gz) < half - 0.5f) { insideRiver = true; break; }
                        var terrain = c.GetTerrain(map);
                        bool isBridge = terrain.bridge || map.terrainGrid.FoundationAt(c)?.bridge == true;
                        if (insideRiver && (!terrain.IsWater && !isBridge || c.GetEdifice(map) != null))
                        {
                            seamGaps++;
                            firstGap ??= $"({gx},{gz}) in chunk ({cx},{cz}) terrain={terrain.defName} edifice={c.GetEdifice(map)?.def.defName ?? "none"}";
                        }
                        if (checkOceanBank && !insideRiver)
                        {
                            var at = generator.Warped(gx, gz);
                            if (worldGrid[grid.TileAtCell(at.x, at.y)].WaterCovered && !terrain.IsWater)
                            {
                                mouthBars++;
                                firstMouthBar ??= $"({gx},{gz}) in chunk ({cx},{cz}) terrain={terrain.defName}";
                            }
                        }
                    }
                }
                for (int t = 0; t < worldGrid.TilesCount && (junctions < 2 || mouths < 2); t++)
                {
                    var td = worldGrid[t];
                    if (td.WaterCovered || td.Rivers == null || td.Rivers.Count == 0) continue;
                    var center = grid.CellOfTile(t);
                    int tcz = GlobalGrid.FloorDiv(Mathf.FloorToInt(center.y), GlobalGrid.ChunkSize);
                    if (grid.IsPolar(tcz) || grid.IsPolar(tcz - 1) || grid.IsPolar(tcz + 1)) continue;
                    if (td.Rivers.Count >= 2 && junctions < 2)
                    {
                        junctions++;
                        var links = td.Rivers.Select(r => (Math.Min(t, r.neighbor.tileId), Math.Max(t, r.neighbor.tileId), r.river.widthOnMap * 0.5f)).ToList();
                        var join = generator.RiverJoin(t, td.Rivers[0].neighbor.tileId);
                        int minCx = GlobalGrid.FloorDiv(Mathf.FloorToInt(join.x - 20f), GlobalGrid.ChunkSize);
                        int maxCx = GlobalGrid.FloorDiv(Mathf.FloorToInt(join.x + 20f), GlobalGrid.ChunkSize);
                        int minCz = GlobalGrid.FloorDiv(Mathf.FloorToInt(join.y - 20f), GlobalGrid.ChunkSize);
                        int maxCz = GlobalGrid.FloorDiv(Mathf.FloorToInt(join.y + 20f), GlobalGrid.ChunkSize);
                        for (int cz = minCz; cz <= maxCz; cz++)
                            for (int cx = minCx; cx <= maxCx; cx++)
                                CheckChunkRiver(cx, cz, links, false);
                    }
                    if (mouths < 2)
                    {
                        var mouth = td.Rivers.FirstOrDefault(r => worldGrid[r.neighbor.tileId].WaterCovered);
                        if (mouth.river != null)
                        {
                            mouths++;
                            int oc = mouth.neighbor.tileId;
                            var ocCell = grid.CellOfTile(oc);
                            var mid = new Vector2(center.x + (Mathf.Repeat(ocCell.x - center.x + halfC, grid.CircumferenceCells) - halfC) * 0.5f, (center.y + ocCell.y) * 0.5f);
                            var links = new List<(int, int, float)> { (Math.Min(t, oc), Math.Max(t, oc), mouth.river.widthOnMap * 0.5f) };
                            int midCx = GlobalGrid.FloorDiv(Mathf.FloorToInt(mid.x), GlobalGrid.ChunkSize);
                            int midCz = GlobalGrid.FloorDiv(Mathf.FloorToInt(mid.y), GlobalGrid.ChunkSize);
                            CheckChunkRiver(midCx, midCz, links, true);
                            int ocCx = GlobalGrid.FloorDiv(Mathf.FloorToInt(ocCell.x), GlobalGrid.ChunkSize);
                            int ocCz = GlobalGrid.FloorDiv(Mathf.FloorToInt(ocCell.y), GlobalGrid.ChunkSize);
                            if (ocCx != midCx || ocCz != midCz)
                                CheckChunkRiver(ocCx, ocCz, links, true);
                        }
                    }
                }
                SelfTest.Check(junctions > 0 && mouths > 0, $"gen: sampled {junctions} river junctions and {mouths} river mouths");
                SelfTest.Check(seamGaps == 0, $"gen: river junctions have no riverbank landbridges across water (gaps={seamGaps} {firstGap})");
                SelfTest.Check(mouthBars == 0, $"gen: river mouths have no riverbank sandbars on ocean tiles (bars={mouthBars} {firstMouthBar})");
            }
            ClearScratch();
            generator.Generate(map, testX, testZ, scratch);

            // Prepare two open pairs across each wrap edge, boxing each edge cell's 3 interior sides so the only
            // adjacent open exit would be across the wrap edge; verify pathing, regions and fog cannot cross.
            int westEdge = (window.EastEdge + 1) % window.Size, southEdge = (window.NorthEdge + 1) % window.Size;
            var eA = new IntVec3(window.EastEdge, 0, window.StartCell.z);
            var wB = new IntVec3(westEdge, 0, window.StartCell.z);
            var nA = new IntVec3(window.StartCell.x, 0, window.NorthEdge);
            var sB = new IntVec3(window.StartCell.x, 0, southEdge);
            ClearFixture(map, new CellRect(eA.x - 1, eA.z - 1, 2, 3));
            ClearFixture(map, new CellRect(wB.x, wB.z - 1, 2, 3));
            ClearFixture(map, new CellRect(nA.x - 1, nA.z - 1, 3, 2));
            ClearFixture(map, new CellRect(sB.x - 1, sB.z, 3, 2));
            var ewBox = new List<Thing>();
            foreach (var d in new[] { new IntVec3(-1, 0, 0), new IntVec3(-1, 0, 1), new IntVec3(-1, 0, -1), new IntVec3(0, 0, 1), new IntVec3(0, 0, -1) })
                ewBox.Add(GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite), eA + d, map));
            foreach (var d in new[] { new IntVec3(0, 0, 1), new IntVec3(0, 0, -1), new IntVec3(1, 0, 1), new IntVec3(1, 0, -1), new IntVec3(1, 0, 0) })
                ewBox.Add(GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite), nA + new IntVec3(d.z, 0, -d.x), map));
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            SelfTest.Check(eA.Standable(map) && wB.Standable(map) && !Reach(map, eA, wB) && !RegionsLinked(map, eA, wB),
                "gen: east-west wrap edge stays open terrain yet blocks pathing and regions invisibly");
            SelfTest.Check(nA.Standable(map) && sB.Standable(map) && !Reach(map, nA, sB) && !RegionsLinked(map, nA, sB),
                "gen: north-south wrap edge stays open terrain yet blocks pathing and regions invisibly");
            map.fogGrid.Refog(new CellRect(wB.x, wB.z, 1, 1));
            map.fogGrid.Unfog(eA);
            FloodFillerFog.FloodUnfog(eA, map);
            SelfTest.Check(map.fogGrid.IsFogged(wB), "gen: flood unfog stops at the invisible wrap edge");
            foreach (var wall in ewBox) wall.Destroy(DestroyMode.Vanish);
            foreach (var rect in new[] { new CellRect(eA.x - 1, eA.z - 1, 2, 3), new CellRect(wB.x, wB.z - 1, 2, 3), new CellRect(nA.x - 1, nA.z - 1, 3, 2), new CellRect(sB.x - 1, sB.z, 3, 2) })
                foreach (var c in rect) map.fogGrid.Unfog(c);
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();

            yield return Until(() => map.mapPawns.FreeColonistsSpawned.Count > 0);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var centerChunk = window.SlotRect(window.Center.x, window.Center.z);
            SelfTest.Check(map.mapPawns.FreeColonistsSpawned.All(p => centerChunk.Contains(p.Position) && p.Position.Standable(map)),
                $"gen: {map.mapPawns.FreeColonistsSpawned.Count} colonists spawned and standing in the centre chunk");
            // The wrap walls cut the torus into one rectangle, so the start's flood unfog must reach all open ground,
            // including across the map seams.
            int open = 0, openFogged = 0;
            foreach (var c in map.AllCells)
                if (c.Standable(map) && !c.Roofed(map)) { open++; if (map.fogGrid.IsFogged(c)) openFogged++; }
            // Pockets walled off by rock legitimately stay fogged; ground the fog flood can reach from the start must not.
            int reachable = 0, reachableFogged = 0;
            map.floodFiller.FloodFill(window.StartCell, c => !(c.GetEdifice(map)?.def.MakeFog ?? false), c =>
            {
                if (!c.Standable(map) || c.Roofed(map)) return;
                reachable++; if (map.fogGrid.IsFogged(c)) reachableFogged++;
            });
            SelfTest.Check(reachableFogged == 0 && reachable > open / 2, $"gen: start reveals all open ground reachable across the map seams (fogged {reachableFogged}/{reachable} reachable; {openFogged}/{open} open unroofed cells fogged in all)");
            foreach (var w in Screenshot("gen_overview", window.StartCell, 200)) yield return w;
            foreach (var w in Screenshot("gen_tile_border", tileBorder, 45)) yield return w;
            if (foundBiomeBorder) foreach (var w in Screenshot("gen_biome_border", biomeBorder, 80)) yield return w;

            int ticks0 = Find.TickManager.TicksGame, frames0 = Time.frameCount;
            var idle = Stopwatch.StartNew();
            var tickTimes = new List<float>();
            yield return Until(() => { tickTimes.Add(Find.TickManager.MeanTickTime); return idle.Elapsed.TotalSeconds >= (SelfTest.NoPerf ? 2 : 30); });
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            using (var process = Process.GetCurrentProcess())
            {
                process.Refresh();
                Log.Message($"[OWTEST] perf gen idleSeconds={idle.Elapsed.TotalSeconds:F1} tps={(Find.TickManager.TicksGame - ticks0) / idle.Elapsed.TotalSeconds:F0} msPerTick={tickTimes.Average():F2} fps={(Time.frameCount - frames0) / idle.Elapsed.TotalSeconds:F0} gcMB={GC.GetTotalMemory(false) / 1048576} privateMB={process.PrivateMemorySize64 / 1048576} workingSetMB={process.WorkingSet64 / 1048576} mapGenS={SelfTest.MapGenSeconds:F2} thingsPerChunk={map.listerThings.AllThings.Count / (float)(window.Slots * window.Slots):F1} plants={map.listerThings.ThingsInGroup(ThingRequestGroup.Plant).Count} pawns={map.mapPawns.AllPawnsSpawnedCount} biome={map.Biome.defName}");
            }
            SelfTest.Check(Find.TickManager.TicksGame > ticks0, "gen: simulation advanced during 30 seconds idle");
            // The first SectionLayer_Gas loads the gas textures once per session; off the main thread they stay missing.
            var gasMat = (Material)AccessTools.Field(typeof(SectionLayer_Gas), "GasMat").GetValue(null);
            SelfTest.Check(gasMat.GetTexture(ShaderPropertyIDs.ToxGasTex) != null && gasMat.GetTexture(ShaderPropertyIDs.DeadlifeDustTex) != null,
                "gen: gas material has its textures");
            {
                // A chunk on the window's z = 0 row restores a 2x4 table whose footprint reaches into the chunk below,
                // which the torus keeps across the map edge (landmark furniture restored from a snapshot did this).
                var rect = window.SlotRect(window.ChunkX[1], window.ChunkZ[1]);
                var snapshot = ChunkSnapshot.Capture(map, rect);
                ChunkSnapshot.UnloadMany(map, new[] { snapshot });
                var table = ThingMaker.MakeThing(ThingDef.Named("Table2x4c"), ThingDefOf.WoodLog);
                table.Position = new IntVec3(rect.minX + 10, 0, rect.minZ); table.Rotation = Rot4.North;
                snapshot.Things.Add(table);
                int errorsBefore = SelfTest.Errors;
                snapshot.Restore(map);
                SelfTest.Check(rect.minZ == 0 && table.Spawned && table.OccupiedRect().Cells.All(c => c.InBounds(map) && rect.Contains(c)) && SelfTest.Errors == errorsBefore,
                    $"gen: a multi-cell thing across the window's map edge restores inside its chunk (at {table.Position}, errors {SelfTest.Errors - errorsBefore})");
            }
            foreach (var w in WrapGlowChecks(window)) yield return w;
            SelfTest.Check(SelfTest.Errors == 0, $"gen: no errors logged ({SelfTest.Errors})");
        }

        public static IEnumerable<Func<bool>> Unknown()
        {
            SelfTest.Check(false, $"unknown self-test mode '{SelfTest.Mode}'");
            yield break;
        }

        static Func<bool> Frames(int n)
        {
            int until = Time.frameCount + n;
            return () => Time.frameCount >= until;
        }

        static Func<bool> Seconds(float s)
        {
            float until = Time.realtimeSinceStartup + s;
            return () => Time.realtimeSinceStartup >= until;
        }

        static Func<bool> Until(Func<bool> done)
        {
            Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
            return () =>
            {
                if (done()) return true;
                if (Find.TickManager.Paused) Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
                return false;
            };
        }

        // A real start drops colonists in pods; the window must survive while they are still in the air.
        public static IEnumerable<Func<bool>> DropPods()
        {
            yield return () => Current.ProgramState == ProgramState.Playing && Find.CurrentMap != null;
            var map = Find.CurrentMap; var window = map.GetComponent<Window>();
            SelfTest.Check(window.Group.Count == 0 && Windows.Anchors(window).Count > 0,
                $"droppods: colonists start in pods (spawned={window.Group.Count}) and the pods anchor the window");
            foreach (var dialog in Find.WindowStack.Windows.Where(d => d.forcePause).ToList()) dialog.Close(false); // scenario intro
            Find.TickManager.CurTimeSpeed = TimeSpeed.Superfast;
            var started = Time.realtimeSinceStartup;
            yield return () => window.Group.Count(p => p.IsColonist) >= 3 || Time.realtimeSinceStartup - started > 60;
            yield return Seconds(5);
            SelfTest.Check(Find.Maps.Contains(map) && Windows.All.Contains(window) && Find.CurrentMap == map,
                "droppods: start window is still open and current after the pods land");
            SelfTest.Check(window.Group.Count(p => p.IsColonist) >= 3 && window.Group.All(p => !map.fogGrid.IsFogged(p.Position)),
                $"droppods: {window.Group.Count} colonists landed on unfogged cells");
        }

        static IEnumerable<Func<bool>> WaitForGame()
        {
            yield return () => Current.ProgramState == ProgramState.Playing && Find.CurrentMap != null;
            yield return Frames(30);
        }

        // Light from vanilla lava crosses the torus's physical map edge, which lies inside the visible world,
        // and stops at the invisible wrap edge, where unrelated chunks meet.
        static IEnumerable<Func<bool>> WrapGlowChecks(Window window)
        {
            var lava = DefDatabase<TerrainDef>.GetNamedSilentFail("LavaDeep");
            if (lava == null) { SelfTest.Info("wrap glow: no LavaDeep without Odyssey; skipped"); yield break; }
            int Glow(Map m, int x, int z) => m.glowGrid.VisualGlowAt(Cylinder.Wrap(new IntVec3(x, 0, z))).r;
            void Light(Map m, int x, int z)
            {
                // Isolate the probes from surrounding Glowforest light sources on both sides.
                foreach (var c in CellRect.CenteredOn(new IntVec3(x, 0, z), 18))
                {
                    var cell = Cylinder.Wrap(c);
                    foreach (var t in cell.GetThingList(m).ToList()) if (!(t is Pawn)) t.Destroy(DestroyMode.Vanish);
                    m.terrainGrid.SetTerrain(cell, TerrainDefOf.Soil); m.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThick);
                }
                m.glowGrid.GlowGridUpdate_First();
                SelfTest.Check(Enumerable.Range(-2, 5).All(dx => Glow(m, x + dx, z) == 0),
                    "gen: lava fixture starts dark on both sides");
                m.terrainGrid.SetTerrain(new IntVec3(x, 0, z), lava);
                m.glowGrid.GlowGridUpdate_First();
            }
            var map = window.map; int size = map.Size.x, z0 = window.StartCell.z + 20;
            if (window.EastEdge == size - 1)
            {
                Light(map, 0, z0);
                SelfTest.Check(Glow(map, 1, z0) > 0 && Glow(map, -1, z0) == 0, $"gen: lava light stops where the wrap edge is the map edge ({Glow(map, 1, z0)} | {Glow(map, -1, z0)})");
                Windows.Relocate(window, window.Center + new IntVec3(3, 0, 0)); yield return () => !Loading.Busy;
                window = Find.CurrentMap.GetComponent<Window>(); map = window.map; z0 = window.StartCell.z + 20;
            }
            if (!SelfTest.Check(window.EastEdge != size - 1, $"gen: wrap edge x={window.EastEdge} is inside the window")) yield break;
            Light(map, 0, z0);
            SelfTest.Check(Glow(map, -1, z0) > 0 && Glow(map, -1, z0) == Glow(map, 1, z0) && Glow(map, -2, z0) == Glow(map, 2, z0),
                $"gen: lava light crosses the map edge symmetrically ({Glow(map, -2, z0)} {Glow(map, -1, z0)} [{Glow(map, 0, z0)}] {Glow(map, 1, z0)} {Glow(map, 2, z0)})");
            foreach (var w in Screenshot("gen_glow_seam", new IntVec3(0, 0, z0), 14)) yield return w;
            int e = window.EastEdge;
            Light(map, e, z0);
            SelfTest.Check(Glow(map, e - 1, z0) > 0 && Glow(map, e + 1, z0) == 0 && Glow(map, e + 2, z0) == 0,
                $"gen: lava light stops at the wrap edge ({Glow(map, e - 1, z0)} [{Glow(map, e, z0)}] | {Glow(map, e + 1, z0)} {Glow(map, e + 2, z0)})");
            map.terrainGrid.SetTerrain(new IntVec3(0, 0, z0), TerrainDefOf.Soil);
            map.glowGrid.GlowGridUpdate_First();
            SelfTest.Check(Glow(map, -1, z0) == 0, "gen: removing the light darkens the cells across the map edge");
        }

        static IEnumerable<Func<bool>> Screenshot(string name, IntVec3 at, float size = 45f)
        {
            var tm = Find.TickManager;
            var speed = tm.CurTimeSpeed;
            tm.CurTimeSpeed = TimeSpeed.Paused;
            Find.CameraDriver.SetRootPosAndSize(at.ToVector3Shifted(), size);
            yield return Seconds(1.5f);
            ScreenshotTaker.TakeNonSteamShot("owtest_" + name);
            SelfTest.Info($"screenshot owtest_{name}.png at {at}");
            yield return Frames(20);
            tm.CurTimeSpeed = speed == TimeSpeed.Paused ? TimeSpeed.Ultrafast : speed;
        }

        static bool Reach(Map map, IntVec3 a, IntVec3 b) =>
            map.reachability.CanReach(a, b, PathEndMode.OnCell, TraverseParms.For(TraverseMode.PassDoors));

        static void BuildWalls(Map map, CellRect outer, bool roof)
        {
            foreach (var c in outer.EdgeCells)
                if (c.InBounds(map) && c.GetEdifice(map) == null)
                    GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite), c, map);
            if (roof)
                foreach (var c in outer.ContractedBy(1)) map.roofGrid.SetRoof(c, RoofDefOf.RoofConstructed);
        }

        // ------------------------------------------------------------------ seam

        /// <summary>Every original neighbour-system probe runs at both seams.</summary>
        public static IEnumerable<Func<bool>> Seam()
        {
            foreach (var w in WaitForGame()) yield return w;
            var map = Find.CurrentMap;
            Cylinder.Enable(map);
            foreach (var w in SeamSystems(map, false)) yield return w;
            foreach (var w in SeamSystems(map, true)) yield return w;
            foreach (var w in TorusMovement(map)) yield return w;

            Find.CameraDriver.SetRootPosAndSize(new IntVec3(0, 0, 0).ToVector3Shifted(), 40f);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            yield return Frames(30);
            int f0 = Time.frameCount, p0 = CylinderRender.GhostPasses;
            var sw = Stopwatch.StartNew();
            yield return () => sw.Elapsed.TotalSeconds >= 5;
            int frames = Time.frameCount - f0, passes = CylinderRender.GhostPasses - p0;
            Log.Message($"{SelfTest.Tag} perf torus corner fps={frames / sw.Elapsed.TotalSeconds:F1} ghostPassesPerFrame={(double)passes / Math.Max(1, frames):F2} frames={frames} seconds={sw.Elapsed.TotalSeconds:F2} gcMB={GC.GetTotalMemory(false) / 1048576}");
            SelfTest.Check(passes == frames * 3, $"torus corner rendering: three ghost passes per frame ({passes}/{frames})");
            SelfTest.Check(SelfTest.Errors == 0, $"no errors logged during the run ({SelfTest.Errors})");
        }

        static IEnumerable<Func<bool>> SeamSystems(Map map, bool north)
        {
            int W = north ? map.Size.z : map.Size.x;
            int mid = (north ? map.Size.x : map.Size.z) / 2;
            string axis = north ? "z" : "x";
            IntVec3 C(int across, int along) => Cylinder.Wrap(north
                ? new IntVec3(mid + along, 0, across) : new IntVec3(across, 0, mid + along));
            void Check(bool ok, string text) => SelfTest.Check(ok, $"{axis} seam: {(north ? text.Replace("x=", "z=").Replace("west", "south") : text)}");
            ClearWrappedRect(map, north ? new CellRect(mid - 32, -12, 64, 24) : new CellRect(-12, mid - 32, 24, 64));
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            Thing Wall(IntVec3 c) => GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite), c, map);

            // Gas: toxic gas released at x=W-1 diffuses to x=0.
            // Vanilla diffusion halves the gas into shuffled directions until the step is under 17, so one release
            // leaves the last direction empty. Keep the source topped up so every neighbour gets gas.
            int gasAcross = 0, gasBack = 0;
            for (int i = 0; i < 400; i++)
            {
                if (i < 60) map.gasGrid.AddGas(C(-1, -25), GasType.ToxGas, 255, false);
                map.gasGrid.Tick();
                gasAcross = Math.Max(gasAcross, map.gasGrid.DensityAt(C(0, -25), GasType.ToxGas));
                gasBack = Math.Max(gasBack, map.gasGrid.DensityAt(C(-2, -25), GasType.ToxGas));
            }
            Check(gasAcross > 0 && gasBack > 0, $"gas: toxic gas released at x={W - 1} spreads across the seam (max density x=0: {gasAcross}, x={W - 2}: {gasBack})");

            // Fire: a fire at x=W-1 in grass spreads to grass at x=0..2.
            for (int x = -3; x <= 2; x++)
                for (int dz = -16; dz <= -14; dz++)
                    ((Plant)GenSpawn.Spawn(ThingDefOf.Plant_Grass, C(x, dz), map)).Growth = 1f;
            FireUtility.TryStartFireIn(C(-1, -15), map, 1f, null);
            var fire = C(-1, -15).GetFirstThing<Fire>(map);
            var trySpread = AccessTools.Method(typeof(Fire), "TrySpread");
            for (int i = 0; i < 200 && fire != null; i++) trySpread.Invoke(fire, null);
            int firesAcross = map.listerThings.ThingsOfDef(ThingDefOf.Fire).Count(f => Enumerable.Range(0, 3).Any(n => Enumerable.Range(-18, 7).Any(d => f.Position == C(n, d))));
            Check(fire != null && firesAcross > 0, $"fire: a fire at x={W - 1} spreads across the seam (fires at x=0..2: {firesAcross})");
            foreach (var t in map.listerThings.ThingsOfDef(ThingDefOf.Fire).Concat(map.listerThings.ThingsOfDef(ThingDefOf.Spark)).ToList()) t.Destroy();

            // Power: conduits at x=W-2..1 form one net.
            var conduits = new[] { -2, -1, 0, 1 }.Select(x => GenSpawn.Spawn(ThingDefOf.PowerConduit, C(x, -5), map)).ToList();
            foreach (var c in conduits) c.SetFaction(Faction.OfPlayer);
            map.powerNetManager.UpdatePowerNetsAndConnections_First();
            var netW = conduits[1].TryGetComp<CompPower>()?.PowerNet;
            var netE = conduits[2].TryGetComp<CompPower>()?.PowerNet;
            Check(netW != null && netW == netE, $"power: conduits either side of the seam share one power net (same net={netW == netE})");

            // Linked walls: a wall at x=0 links to a wall at x=W-1, and not to an empty cell there.
            var wallW = Wall(C(-1, 5));
            var wallE = Wall(C(0, 5));
            var lone = Wall(C(0, 8));
            var linked = wallE.Graphic as Graphic_Linked;
            bool linksWall = linked != null && linked.ShouldLinkWith(wallE.Position + (north ? IntVec3.South : IntVec3.West), wallE);
            bool linksEmpty = linked != null && linked.ShouldLinkWith(lone.Position + (north ? IntVec3.South : IntVec3.West), lone);
            Check(linksWall && !linksEmpty, $"linked walls: a wall at x=0 links west to a wall at x={W - 1} ({linksWall}) but not to an empty cell ({linksEmpty}); graphic={wallE.Graphic?.GetType().Name}");

            // Map mesh: changing a building at x=0 redraws the section across the seam.
            var section = map.mapDrawer.SectionAt(C(-1, 5));
            section.dirtyFlags = 0;
            map.mapDrawer.MapMeshDirty(C(0, 5), (ulong)MapMeshFlagDefOf.Buildings);
            Check(section.dirtyFlags != 0, $"map mesh: a building change at x=0 dirties the section at x={W - 1}");

            // Temperature: heat pushed into a wall at x=0 warms the room behind it at x=W-3..W-1.
            for (int x = -4; x <= 0; x++)
                for (int dz = 13; dz <= 17; dz++)
                {
                    var c = C(x, dz);
                    if (x == -4 || x == 0 || dz == 13 || dz == 17) Wall(c);
                    else map.roofGrid.SetRoof(c, RoofDefOf.RoofConstructed);
                }
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            var room = C(-2, 15).GetRoom(map);
            bool enclosed = room != null && !room.UsesOutdoorTemperature;
            if (enclosed) room.Temperature = 20f;
            GenTemperature.PushHeat(C(0, 15), map, 1000f);
            float temp = room?.Temperature ?? 0f;
            Check(enclosed && temp > 20.5f, $"temperature: heat pushed into the seam wall at x=0 warms the room at x={W - 3}..{W - 1} (enclosed={enclosed}, 20 -> {temp:F1} C)");

            // Blight: blight on a crop at x=W-1 spreads to the crop at x=0.
            var rice = DefDatabase<ThingDef>.GetNamed("Plant_Rice");
            Plant Crop(IntVec3 c) { var p = (Plant)GenSpawn.Spawn(rice, c, map); p.sown = true; p.Growth = 0.5f; return p; }
            var cropW = Crop(C(-1, 25));
            var cropE = Crop(C(0, 25));
            bool blightable = cropE.BlightableNow;
            cropW.CropBlighted();
            cropW.Blight?.TryReproduceNow();
            Check(blightable && cropE.Blighted, $"blight: blight at x={W - 1} spreads to the crop at x=0 (blightable={blightable}, blighted={cropE.Blighted})");


            for (int across = -12; across < 12; across++)
                for (int along = -32; along < 32; along++) map.fogGrid.Unfog(C(across, along));
            foreach (var w in Screenshot(north ? "torus_z" : "seam_systems", C(-1, 0), 40f)) yield return w;
        }

        // Split a virtual rectangle into up to four ordinary map rectangles before clearing it.
        static void ClearWrappedRect(Map map, CellRect rect)
        {
            for (int x = rect.minX; x <= rect.maxX;)
            {
                int wx = GlobalGrid.Mod(x, map.Size.x), width = Math.Min(rect.maxX - x + 1, map.Size.x - wx);
                for (int z = rect.minZ; z <= rect.maxZ;)
                {
                    int wz = GlobalGrid.Mod(z, map.Size.z), height = Math.Min(rect.maxZ - z + 1, map.Size.z - wz);
                    ClearFixture(map, new CellRect(wx, wz, width, height));
                    z += height;
                }
                x += width;
            }
        }

        static int TorusDistSq(IntVec3 a, IntVec3 b)
        {
            int dx = Cylinder.DeltaX(a.x, b.x), dz = Cylinder.DeltaZ(a.z, b.z);
            return dx * dx + dz * dz;
        }

        static bool RegionsLinked(Map map, IntVec3 a, IntVec3 b)
        {
            var ra = map.regionGrid.GetValidRegionAt(a);
            var rb = map.regionGrid.GetValidRegionAt(b);
            return ra != null && rb != null && (ra == rb || ra.links.Any(l => l.GetOtherRegion(ra) == rb));
        }

        static IEnumerable<Func<bool>> TorusMovement(Map map)
        {
            int W = map.Size.x, H = map.Size.z;
            var pawn = map.mapPawns.FreeColonistsSpawned.First();
            foreach (string axis in new[] { "x", "z", "corner" })
            {
                int cx = axis == "z" ? W / 2 + 80 : 0, cz = axis == "x" ? H / 2 + 80 : 0;
                IntVec3 C(int x, int z) => Cylinder.Wrap(new IntVec3(cx + x, 0, cz + z));
                ClearWrappedRect(map, new CellRect(cx - 8, cz - 8, 16, 16));
                // A 5x5 interior spans the tested seam(s), including all four corners of the map.
                for (int x = -3; x <= 3; x++)
                    for (int z = -3; z <= 3; z++)
                    {
                        var c = C(x, z);
                        if (Math.Abs(x) == 3 || Math.Abs(z) == 3)
                            GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite), c, map);
                        else map.roofGrid.SetRoof(c, RoofDefOf.RoofConstructed);
                    }
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                var a = axis == "x" ? C(-2, 0) : axis == "z" ? C(0, -2) : C(-2, -2);
                var b = axis == "x" ? C(1, 0) : axis == "z" ? C(0, 1) : C(1, 1);
                var room = a.GetRoom(map);
                SelfTest.Check(room != null && room == b.GetRoom(map) && room.CellCount == 25 && !room.TouchesMapEdge && !room.UsesOutdoorTemperature,
                    $"torus {axis} room: one enclosed 5x5 room (cells={room?.CellCount}, same room={room == b.GetRoom(map)}, edge={room?.TouchesMapEdge})");
                bool linked = axis == "x" ? RegionsLinked(map, C(-1, 0), C(0, 0))
                    : axis == "z" ? RegionsLinked(map, C(0, -1), C(0, 0))
                    : RegionsLinked(map, C(-1, -1), C(0, -1)) && RegionsLinked(map, C(0, -1), C(0, 0))
                      && RegionsLinked(map, C(-1, -1), C(-1, 0)) && RegionsLinked(map, C(-1, 0), C(0, 0));
                SelfTest.Check(linked, $"torus {axis} regions linked={linked}");
                using (var path = map.pathFinder.FindPathNow(a, b, TraverseParms.For(TraverseMode.PassDoors)))
                    SelfTest.Check(Reach(map, a, b) && path.Found && path.NodesLeftCount >= 4 && path.NodesLeftCount <= 5,
                        $"torus {axis} path: {a} -> {b}, found={path.Found}, nodes={path.NodesLeftCount} (straight line=4)");
                // Spawn/despawn an interior barrier after regions already exist. This exercises incremental
                // connectivity and dirtying on the far side of the seam, including the wrapped corner.
                var barrier = new List<Thing>();
                for (int n = -2; n <= 2; n++)
                    barrier.Add(GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite),
                        axis == "z" ? C(n, -1) : C(-1, n), map));
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                bool blocked = !Reach(map, a, b);
                foreach (var wall in barrier) wall.Destroy(DestroyMode.Vanish);
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                using (var path = map.pathFinder.FindPathNow(a, b, TraverseParms.For(TraverseMode.PassDoors)))
                    SelfTest.Check(blocked && Reach(map, a, b) && path.Found && path.NodesLeftCount <= 5,
                        $"torus {axis} dirtying: barrier blocks={blocked}, removal restores a short path={path.Found}, nodes={path.NodesLeftCount}");
                foreach (var c in new CellRect(cx - 8, cz - 8, 16, 16)) map.fogGrid.Unfog(Cylinder.Wrap(c));
                pawn.jobs.StopAll();
                pawn.Position = a;
                pawn.Notify_Teleported();
                pawn.drafter.Drafted = true;
                pawn.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Goto, b), JobCondition.InterruptForced);
                var sw = Stopwatch.StartNew();
                yield return Until(() => pawn.Position == b || pawn.Dead || sw.Elapsed.TotalSeconds >= 30);
                SelfTest.Check(pawn.Position == b && !pawn.Dead, $"torus {axis} walk: ordinary path {a} -> {b}, arrived={pawn.Position == b}");
                foreach (var c in new CellRect(cx - 8, cz - 8, 16, 16)) map.fogGrid.Unfog(Cylinder.Wrap(c));
                if (axis == "corner")
                    foreach (var w in Screenshot("torus_corner", C(0, 0), 40f)) yield return w;
            }
        }

        // A walk across 20+ chunks lasts days of game time; without this the walkers starve or collapse.
        static void KeepAlive(List<Pawn> pawns)
        {
            foreach (var p in pawns)
            {
                if (p.Dead || p.needs == null) continue;
                foreach (var need in new Need[] { p.needs.food, p.needs.rest, p.needs.joy, p.needs.mood }) if (need != null) need.CurLevel = need.MaxLevel;
                if (p.InMentalState) p.mindState.mentalStateHandler.Reset();
            }
        }

        public static IEnumerable<Func<bool>> Chunks()
        {
            Windows.AutoSplit = false;
            CatchUp.Enabled = false;
            foreach (var wait in WaitForGame()) yield return wait;
            var map = Find.CurrentMap; var window = map.GetComponent<Window>();
            if (!SelfTest.Check(window.Initialized && Cylinder.On(map) && map.Size.x == SelfTest.Size, $"chunks: normal {SelfTest.Size}x{SelfTest.Size} start window")) yield break;
            window.AutoMove = false;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var group = window.Group.Where(p => p.IsColonistPlayerControlled).ToList();
            if (!SelfTest.Check(group.Count >= 2, "chunks: group contains at least two colonists")) yield break;
            // Check a real edge cell keeps its contents.
            var edgeCell = new IntVec3(window.EastEdge, 0, group[0].Position.z);
            ClearFixture(map, new CellRect(edgeCell.x, edgeCell.z, 1, 1));
            var edgeItem = ThingMaker.MakeThing(ThingDefOf.Steel); edgeItem.stackCount = 19;
            GenSpawn.Spawn(edgeItem, edgeCell, map);
            map.roofGrid.SetRoof(edgeCell, RoofDefOf.RoofConstructed); map.snowGrid.SetDepth(edgeCell, .375f);
            ulong edgeHash = ChunkSnapshot.Capture(map, new[] { edgeCell }).ContentHash();
            SelfTest.Check(edgeItem.Spawned && edgeHash == ChunkSnapshot.Capture(map, new[] { edgeCell }).ContentHash(), "chunks: wrap-edge cell keeps real contents, roof and snow");
            var global = window.GlobalCell(group[0].Position);
            int markX = GlobalGrid.FloorDiv(global.x, 50) + 2, markZ = GlobalGrid.FloorDiv(global.z, 50);
            var marked = window.SlotRect(markX, markZ); var center = marked.CenterCell;
            // A small prepared fixture avoids mountain/water starts invalidating the markers.
            ClearFixture(map, CellRect.CenteredOn(center, 8));
            GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite), center, map);
            var steel = ThingMaker.MakeThing(ThingDefOf.Steel); steel.stackCount = 37;
            GenSpawn.Spawn(steel, center + new IntVec3(2, 0, 0), map);
            var bed = ThingMaker.MakeThing(ThingDefOf.Bed, ThingDefOf.WoodLog); bed.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(bed, center + new IntVec3(4, 0, 0), map, Rot4.East);
            var animal = PawnGenerator.GeneratePawn(DefDatabase<PawnKindDef>.GetNamed("Deer"));
            GenSpawn.Spawn(animal, center + new IntVec3(-4, 0, 0), map);
            // Keep the animal inside this chunk while simulation runs.
            BuildWalls(map, CellRect.CenteredOn(animal.Position, 2), false);
            var plant = (Plant)GenSpawn.Spawn(ThingDefOf.Plant_Grass, center + new IntVec3(0, 0, 3), map);
            plant.Growth = .6f;
            map.designationManager.AddDesignation(new Designation(plant, DesignationDefOf.CutPlant));
            var zone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
            map.zoneManager.RegisterZone(zone); zone.AddCell(center + new IntVec3(2, 0, 0));
            foreach (var c in marked) map.fogGrid.Unfog(c);
            string animalId = animal.ThingID;
            var before = ChunkSnapshot.Capture(map, marked.Cells);
            ulong initialHash = before.ContentHash();
            // Verify the exact freshly marked state synchronously, before normal ecology changes it.
            before.Unload(map); before.Restore(map);
            SelfTest.Check(before.Things.OfType<Pawn>().All(p => p.Spawned && p.pather.nextCell == p.Position && p.flight != null),
                "chunks: restored pawns initialize path and flight trackers at their current cells");
            SelfTest.Check(initialHash == ChunkSnapshot.Capture(map, marked.Cells).ContentHash(), $"chunks: marked fixture immediate exact round trip hash={initialHash:X16}");
            foreach (var wait in Screenshot("chunks_marked", center, 35)) yield return wait;
            var recycles = new List<Window.RecycleInfo>();
            ulong frozenHash = 0; bool wasUnloaded = false, wasReturned = false;
            Window.AfterRecycle = (w, info) =>
            {
                recycles.Add(info);
                SelfTest.CheckTiming(info.WorstStepMs <= 351, $"chunks: recycle worst step {info.WorstStepMs:F1} ms <= 351 ms");
                SelfTest.Check(info.Leftovers == 0, "chunks: reused slots were empty before loading/generating");
                var stored = ChunkStore.Current.Snapshots.FirstOrDefault(s => s.X == GlobalGrid.Mod(markX, GlobalGrid.Current.CircumferenceChunks) && s.Z == markZ);
                if (stored != null && !wasUnloaded) { frozenHash = stored.ContentHash(); wasUnloaded = true; SelfTest.Info($"chunks: frozen marked hash={frozenHash:X16} initial={initialHash:X16}"); }
                var listed = new HashSet<Thing>(map.listerThings.AllThings);
                SelfTest.Check(info.Unloaded.All(t => !t.Spawned && !listed.Contains(t)), "chunks: unloaded things absent from map listers");
                SelfTest.Check(map.listerThings.AllThings.All(t => t.Spawned) && ((ThingOwner<Thing>)map.spawnedThings).InnerListForReading.All(t => t.Spawned), "chunks: no despawned things in listers");
                SelfTest.Check(!map.reservationManager.ReservationsReadOnly.Any(r => r.Target.HasThing && info.Unloaded.Contains(r.Target.Thing)), "chunks: no reservations on unloaded things");
                SelfTest.Check(map.mapPawns.AllPawnsSpawned.All(p => p.CurJob == null || new[] { p.CurJob.targetA, p.CurJob.targetB, p.CurJob.targetC }.All(t => !t.HasThing || !info.Unloaded.Contains(t.Thing))), "chunks: no jobs on unloaded things");
                SelfTest.Check(info.Slots.SelectMany(r => r.Cells).All(c => !c.Walkable(map) || map.regionGrid.GetValidRegionAt(c) != null), "chunks: every walkable recycled cell has a valid region");
                int west = (w.EastEdge + 1) % w.Size, south = (w.NorthEdge + 1) % w.Size;
                bool cleanEdge =
                    !RegionsLinked(map, new IntVec3(w.EastEdge, 0, w.Size / 2), new IntVec3(west, 0, w.Size / 2)) &&
                    !RegionsLinked(map, new IntVec3(w.Size / 2, 0, w.NorthEdge), new IntVec3(w.Size / 2, 0, south));
                SelfTest.Check(cleanEdge, "chunks: invisible wrap edge blocks region links");
                SelfTest.Check(info.Slots.SelectMany(r => r.Cells).Where(c => c.Walkable(map) && !map.fogGrid.IsFogged(c)).All(c => map.regionGrid.GetValidRegionAt(c) != null), "chunks: unfogged recycled ground has valid regions");
            };
            // Recycles are sliced over frames and the map ticks between steps, so compare right after the restore.
            // The fixture is away from either wrap-edge line and the slot's own edge is sealed only after this hook.
            Windows.Restored = (w, c) =>
            {
                if (!wasUnloaded || wasReturned || GlobalGrid.Mod(c.x, GlobalGrid.Current.CircumferenceChunks) != GlobalGrid.Mod(markX, GlobalGrid.Current.CircumferenceChunks) || c.z != markZ) return;
                ulong returned = ChunkSnapshot.Capture(map, marked.Cells).ContentHash();
                SelfTest.Check(returned == frozenHash, $"chunks: frozen chunk hash matches on return ({frozenHash:X16}/{returned:X16})");
                SelfTest.Check(map.mapPawns.AllPawnsSpawned.Any(p => p.ThingID == animalId), $"chunks: same wild animal {animalId} returned");
                wasReturned = true;
            };
            window.AutoMove = true;
            // The fixture sits 2 chunks east and unloads after ~10 chunks east; return over the same route, then both z directions.
            foreach (var direction in new[] { (1, 0, 11), (-1, 0, 11), (0, 1, 4), (0, -1, 4) })
            {
                int count = window.Recycles;
                window.WalkGroup(direction.Item1, direction.Item2, direction.Item3);
                yield return Until(() => { KeepAlive(group); return !window.Walking && !Loading.Busy; });
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                SelfTest.Check(window.Recycles - count >= (direction.Item2 == 0 ? 4 : 2), $"chunks: walked ({direction.Item1},{direction.Item2}) with {window.Recycles - count} recycles");
                if (direction.Item1 == 1)
                {
                    // Marked chunk is unloaded west of the window; verify AoE2 frozen capture & undiscovered opaque grey border.
                    SelfTest.Check(ChunkStore.Current.TryGetFrozen(markX, markZ, out var frozenJpg) && frozenJpg.Length > 0,
                        "chunks: unloaded chunk captured a frozen snapshot image");
                    var westBorder = new IntVec3(window.OriginX * 50, 0, markZ * 50 + 25);
                    CylinderRender.JumpCameraGlobal(window, westBorder.x, westBorder.z);
                    Find.CameraDriver.SetRootSize(38f);
                    yield return Frames(5);
                    SelfTest.Check(BorderFogDrawer.LastFrozenQuads > 0, $"chunks: west border draws frozen grey-overtone chunks ({BorderFogDrawer.LastFrozenQuads})");
                    ScreenshotTaker.TakeNonSteamShot("owtest_chunks_border_frozen");
                    SelfTest.Info("screenshot owtest_chunks_border_frozen.png");
                    yield return Frames(20);
                    var eastBorder = new IntVec3((window.OriginX + window.Slots) * 50, 0, markZ * 50 + 25);
                    CylinderRender.JumpCameraGlobal(window, eastBorder.x, eastBorder.z);
                    Find.CameraDriver.SetRootSize(38f);
                    yield return Frames(5);
                    SelfTest.Check(BorderFogDrawer.LastOpaqueQuads > 0, $"chunks: east border draws opaque grey undiscovered chunks ({BorderFogDrawer.LastOpaqueQuads})");
                    ScreenshotTaker.TakeNonSteamShot("owtest_chunks_border_undiscovered");
                    SelfTest.Info("screenshot owtest_chunks_border_undiscovered.png");
                    yield return Frames(20);
                    Find.CameraDriver.JumpToCurrentMapLoc(group[0].Position);
                }
                if (direction.Item1 == -1) foreach (var wait in Screenshot("chunks_returned", center, 35)) yield return wait;
            }
            SelfTest.Check(wasUnloaded && wasReturned && recycles.Count >= 9, $"chunks: marked chunk unloaded/returned over {recycles.Count} recycles");
            // Straggler: leave a drafted colonist `spread` chunks west, walk the rest as far east.
            window.AutoMove = false;
            // Wildlife can down a walker (then another carries it) during the long dense-forest walk.
            foreach (var p in group.Where(p => !p.Spawned)) SelfTest.Info($"chunks: {p.LabelShort} not spawned (dead={p.Dead} downed={p.Downed} held={p.ParentHolder})");
            group = group.Where(p => p.Spawned).ToList();
            if (!SelfTest.Check(group.Count >= 2, "chunks: two spawned colonists for the straggler check")) yield break;
            var straggler = group.Last();
            var anchor = window.GlobalCell(group[0].Position);
            anchor = new IntVec3(GlobalGrid.FloorDiv(anchor.x, 50) * 50 + 25, 0, GlobalGrid.FloorDiv(anchor.z, 50) * 50 + 25);
            int spread = (window.Slots - 1) / 2 - 1; // 6 chunks in a 15-chunk window; the walk makes the span exceed the spread limit
            Teleport(straggler, window.LocalCell(anchor + new IntVec3(-spread * 50, 0, 0)));
            var stragglerChunk = window.GlobalCell(straggler.Position);
            foreach (var pawn in group.Where(p => p != straggler)) Teleport(pawn, window.LocalCell(anchor));
            int oldMessages = window.SpreadMessages;
            window.AutoMove = true;
            window.WalkGroup(1, 0, spread, group.Where(p => p != straggler));
            yield return Until(() => { KeepAlive(group); return !window.Walking && !Loading.Busy; });
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            window.AutoMove = false;
            int oldX = window.OriginX;
            window.UpdateWindow();
            yield return () => !Loading.Busy;
            SelfTest.Check(window.OriginX == oldX && window.SpreadMessages > oldMessages && window.Owns(GlobalGrid.FloorDiv(stragglerChunk.x, 50), GlobalGrid.FloorDiv(stragglerChunk.z, 50)), "chunks: straggler stops x movement, shows message and remains loaded");
            foreach (var pawn in group) Teleport(pawn, window.LocalCell(anchor));
            Window.AfterRecycle = null; Windows.Restored = null;
            window.AutoMove = false;
            double average = recycles.Average(r => r.TotalMs);
            SelfTest.CheckTiming(recycles.All(r => r.WorstStepMs <= 351), $"chunks: all {recycles.Count} completed jobs worst step <= 351 ms (max {recycles.Max(r => r.WorstStepMs):F1})");
            SelfTest.Info($"chunks: average recycle work {average:F1} ms, spread over frames");
            // Pause throughout the save/load comparison. Static coroutine state survives the queued load.
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var loadedHashes = LoadedHashes(map);
            var storedHashes = StoreHashes();
            string ownership = window.DumpOwnership();
            int frozenCount = ChunkStore.Current.FrozenTiles.Count;
            var sample = ChunkStore.Current.Snapshots.FirstOrDefault();
            string scratch = System.IO.Path.Combine(LoadedModManager.GetMod<OpenWorldMod>().Content.RootDir, "maintenance", "2026-12-09", "m1-snapshots", "runtime");
            System.IO.Directory.CreateDirectory(scratch);
            if (sample != null)
            {
                string path = System.IO.Path.Combine(scratch, "snapshot.xml");
                System.IO.File.WriteAllText(path, Scribe.saver.DebugOutputFor(sample));
                SelfTest.Info($"perf snapshotKB={new System.IO.FileInfo(path).Length / 1024d:F1}");
            }
            SelfTest.Check(ChunkStore.Current.SaveVersion == ChunkStore.CurrentSaveVersion, $"chunks: new game has save version {ChunkStore.CurrentSaveVersion} ({ChunkStore.Current.SaveVersion})");
            string saveName = "OpenWorld_chunks_selftest";
            GameDataSaveLoader.SaveGame(saveName);
            SelfTest.Info($"perf saveKB={new System.IO.FileInfo(GenFilePaths.FilePathForSavedGame(saveName)).Length / 1024d:F1}");
            var oldGame = Current.Game;
            GameDataSaveLoader.LoadGame(saveName);
            yield return () => Current.Game != oldGame && Current.ProgramState == ProgramState.Playing && Find.CurrentMap != null && Find.CurrentMap != map && Find.CurrentMap.GetComponent<Window>().Initialized;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            map = Find.CurrentMap; window = map.GetComponent<Window>(); window.AutoMove = false;
            SelfTest.Check(loadedHashes.SequenceEqual(LoadedHashes(map)), $"chunks: all {loadedHashes.Count} loaded chunk hashes survive save/load");
            SelfTest.Check(storedHashes.SequenceEqual(StoreHashes()), "chunks: snapshot count and every stored hash survive save/load");
            SelfTest.Check(ChunkStore.Current.LoadedFromSave && ChunkStore.Current.SaveVersion == ChunkStore.CurrentSaveVersion, $"chunks: save version {ChunkStore.Current.SaveVersion} survives save/load");
            SelfTest.Check(ownership == window.DumpOwnership(), "chunks: origin and ownership table survive save/load");
            SelfTest.Check(Cylinder.On(map) && ChunkStore.Current.FrozenTiles.Count == frozenCount, "chunks: torus and frozen tiles survive save/load");
            foreach (var wait in Screenshot("chunks_loaded", center, 35)) yield return wait;
            int ticks = Find.TickManager.TicksGame; var timer = Stopwatch.StartNew();
            yield return Until(() => timer.Elapsed.TotalSeconds >= (SelfTest.NoPerf ? 1 : 10));
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Info($"perf chunks tps={(Find.TickManager.TicksGame - ticks) / timer.Elapsed.TotalSeconds:F1} msPerTick={Find.TickManager.MeanTickTime:F2} gcMB={GC.GetTotalMemory(false) / 1048576} privateMB={Process.GetCurrentProcess().PrivateMemorySize64 / 1048576} recycleMeanMs={average:F1}");
            TestLegacySnapshotRoundTrip(map, window.SlotRect(window.Center.x + 2, window.Center.z), scratch);
            SelfTest.Check(SelfTest.Errors == 0, $"chunks: zero red errors ({SelfTest.Errors})");
            CatchUp.Enabled = true; Windows.AutoSplit = true;
        }

        static void TestLegacySnapshotRoundTrip(Map map, CellRect targetRect, string scratchDir)
        {
            const int oldOriginX = 350, oldOriginZ = 200, stride = 800;
            byte[] DeflateBytes(byte[] raw)
            {
                using var ms = new MemoryStream();
                using (var ds = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionLevel.Optimal, true))
                    ds.Write(raw, 0, raw.Length);
                return ms.ToArray();
            }
            string indicesB64 = Convert.ToBase64String(DeflateBytes(DataSerializeUtility.SerializeInt(2500, i => (oldOriginZ + i / 50) * stride + (oldOriginX + i % 50))));
            int[] values = new int[2500 * 8];
            for (int i = 0; i < 2500; i++) values[i * 8] = 1;
            string gridsB64 = Convert.ToBase64String(DeflateBytes(DataSerializeUtility.SerializeInt(values)));
            string xml = $@"<?xml version=""1.0"" encoding=""utf-8""?>
<root>
  <snapshot>
    <x>7</x>
    <z>4</z>
    <unloadTick>123</unloadTick>
    <cellCount>2500</cellCount>
    <cellStride>{stride}</cellStride>
    <cellIndicesDeflate>{indicesB64}</cellIndicesDeflate>
    <palette><li>Soil</li></palette>
    <gridsDeflate>{gridsB64}</gridsDeflate>
    <things>
      <li Class=""RimWorld.Plant"">
        <def>Plant_Grass</def>
        <id>Plant_Grass9999001</id>
        <map>-1</map>
        <pos>(355, 0, 207)</pos>
        <health>85</health>
        <growth>0.42</growth>
        <age>1200</age>
        <sown>False</sown>
      </li>
      <li Class=""RimWorld.Mineable"">
        <def>MineableSteel</def>
        <id>MineableSteel9999002</id>
        <map>-1</map>
        <pos>(360, 0, 210)</pos>
        <health>1500</health>
        <canChangeTerrainOnDestroyed>True</canChangeTerrainOnDestroyed>
      </li>
    </things>
    <designations />
    <zones />
    <areas />
    <plans />
    <terrainTimers />
  </snapshot>
</root>";
            string path = Path.Combine(scratchDir, "legacy_snapshot.xml");
            File.WriteAllText(path, xml);
            ChunkSnapshot legacy = null;
            Scribe.loader.InitLoading(path);
            try { Scribe_Deep.Look(ref legacy, "snapshot"); }
            finally { Scribe.loader.FinalizeLoading(); }
            bool loadedOk = legacy != null && legacy.CellCount == 2500 && legacy.OriginX == oldOriginX && legacy.OriginZ == oldOriginZ &&
                legacy.CellAt(0) == new IntVec3(oldOriginX, 0, oldOriginZ) &&
                legacy.CellAt(2499) == new IntVec3(oldOriginX + 49, 0, oldOriginZ + 49) &&
                legacy.Things.Count == 2;
            SelfTest.Check(loadedOk, "chunks: legacy snapshot cellStride and things deserialize cleanly");
            if (!loadedOk) return;
            legacy.Rebase(targetRect);
            ClearFixture(map, targetRect);
            legacy.Restore(map, metadata: false);
            var plantPos = new IntVec3(targetRect.minX + 5, 0, targetRect.minZ + 7);
            var rockPos = new IntVec3(targetRect.minX + 10, 0, targetRect.minZ + 10);
            var restoredPlant = plantPos.GetPlant(map);
            var restoredRock = rockPos.GetEdifice(map) as Mineable;
            var repacked = ChunkSnapshot.Capture(map, targetRect, metadata: false);
            SelfTest.Check(restoredPlant != null && Math.Abs(restoredPlant.Growth - 0.42f) < 0.001f && restoredPlant.Age == 1200 &&
                restoredRock != null && restoredRock.def == ThingDef.Named("MineableSteel") &&
                repacked.PackedPlants?.Length == 1 && repacked.PackedRocks?.Length == 1 && repacked.Things.Count == 0,
                "chunks: legacy snapshot rebases, restores, and repacks into compact arrays");
        }
        public static IEnumerable<Func<bool>> Catchup()
        {
            bool savedAway = AwayEvents.Enabled;
            AwayEvents.Enabled = false;
            try
            {
                foreach (var wait in WaitForGame()) yield return wait;
                var map = Find.CurrentMap; var window = map.GetComponent<Window>();
                if (!SelfTest.Check(window.Initialized && window.Group.Count > 0, "catchup: start window and group")) yield break;
                window.AutoMove = false; CatchUp.Enabled = true;
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                var group = window.Group.ToList();
                var positions = group.Select(p => p.Position).ToList();
                var global = window.GlobalCell(group[0].Position);
                int x = GlobalGrid.FloorDiv(global.x, 50) + 2, z = GlobalGrid.FloorDiv(global.z, 50);
                var rect = window.SlotRect(x, z); var center = rect.CenterCell;
                ClearFixture(map, CellRect.CenteredOn(center, 8));
                foreach (var c in rect) map.fogGrid.Unfog(c);
                Thing Spawn(string def, int dx, int dz) => GenSpawn.Spawn(ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed(def)), center + new IntVec3(dx, 0, dz), map);
                Plant Crop(int dx, int dz)
                {
                    var p = (Plant)Spawn("Plant_Potato", dx, dz); p.Growth = .01f; p.Age = 2000; p.sown = true; return p;
                }
                var crops = Enumerable.Range(0, 5).Select(i => Crop(-6 + i, -6)).ToList();
                var roofed = Crop(4, 3);
                BuildWalls(map, CellRect.CenteredOn(roofed.Position, 2), true);
                var oldPlant = (Plant)Spawn("Plant_Grass", 0, -6);
                oldPlant.Growth = .5f; oldPlant.Age = oldPlant.def.plant.LifespanTicks - 1;
                var oldPlantCell = oldPlant.Position; int oldPlantLifespan = oldPlant.def.plant.LifespanTicks;
                var meat = Spawn("Meat_Cow", -6, -3); meat.stackCount = 20;
                var rot = meat.TryGetComp<CompRottable>();
                if (!SelfTest.Check(rot != null && rot.PropsRot.rotDestroys, "catchup: raw meat destroys on rot")) yield break;
                // Make even a partially thawed seasonal gap exercise destruction.
                rot.RotProgress = rot.PropsRot.TicksToRotStart - 1;
                float rot0 = rot.RotProgress;
                var wood = Spawn("WoodLog", -3, -3); wood.stackCount = 20; int hp0 = wood.HitPoints;
                var torch = Spawn("TorchLamp", 0, -3).TryGetComp<CompRefuelable>();
                torch.Refuel(torch.Props.fuelCapacity); float fuel0 = torch.Fuel;
                var battery = Spawn("Battery", 3, -3).TryGetComp<CompPowerBattery>();
                battery.SetStoredEnergyPct(1); float energy0 = battery.StoredEnergy;
                var animal = PawnGenerator.GeneratePawn(DefDatabase<PawnKindDef>.GetNamed("Deer"));
                GenSpawn.Spawn(animal, center + new IntVec3(-4, 0, 3), map);
                BuildWalls(map, CellRect.CenteredOn(animal.Position, 2), false);
                long age0 = animal.ageTracker.AgeBiologicalTicks;
                var regrowthRect = new CellRect(center.x - 20, center.z - 20, 10, 10);
                ClearFixture(map, regrowthRect);
                var snowCells = new[] { center + new IntVec3(8, 0, -7), center + new IntVec3(9, 0, -7), roofed.Position };
                foreach (var c in snowCells.Take(2))
                {
                    foreach (var t in c.GetThingList(map).ToList()) t.Destroy(DestroyMode.Vanish);
                    map.roofGrid.SetRoof(c, null); map.terrainGrid.SetTerrain(c, TerrainDefOf.Soil);
                }
                var snow0 = new[] { .25f, .8f, .6f };
                for (int i = 0; i < snowCells.Length; i++) map.snowGrid.SetDepth(snowCells[i], snow0[i]);
                ClearFixture(map, new CellRect(center.x - 20, center.z + 8, 17, 10));
                var solar = Spawn("SolarGenerator", -17, 12).TryGetComp<CompPowerPlantSolar>();
                var netBattery = Spawn("Battery", -10, 12).TryGetComp<CompPowerBattery>();
                var lamp = Spawn("StandingLamp", -6, 12).TryGetComp<CompPowerTrader>();
                solar.parent.SetFaction(Faction.OfPlayer); netBattery.parent.SetFaction(Faction.OfPlayer); lamp.parent.SetFaction(Faction.OfPlayer);
                for (int dx = -14; dx <= -6; dx++) if (dx != -10) Spawn("PowerConduit", dx, 12).SetFaction(Faction.OfPlayer);
                map.powerNetManager.UpdatePowerNetsAndConnections_First();
                netBattery.SetStoredEnergyPct(0); lamp.PowerOn = true;
                SelfTest.Check(netBattery.PowerNet != null && netBattery.PowerNet == solar.PowerNet && netBattery.PowerNet == lamp.PowerNet,
                    "catchup: solar, empty battery and lamp share a closed net");
                (Thing meat, CompRottable rot, CompPowerTrader power) Freezer(int dx, int chargedBatteries)
                {
                    var roomCenter = center + new IntVec3(dx, 0, 17);
                    var roomRect = CellRect.CenteredOn(roomCenter, 2);
                    ClearFixture(map, new CellRect(roomRect.minX, roomRect.minZ, 5, 9));
                    var coolerCell = roomCenter + IntVec3.North * 2;
                    var cooler = ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("Cooler"));
                    cooler.SetFaction(Faction.OfPlayer);
                    GenSpawn.Spawn(cooler, coolerCell, map, Rot4.North);
                    BuildWalls(map, roomRect, true);
                    cooler.TryGetComp<CompTempControl>().TargetTemperature = -20;
                    var power = cooler.TryGetComp<CompPowerTrader>();
                    int batteries = Math.Max(1, chargedBatteries);
                    var bank = new List<CompPowerBattery>();
                    for (int i = 0; i < batteries; i++)
                    {
                        int bx = dx + i - 1;
                        Spawn("PowerConduit", bx, 20).SetFaction(Faction.OfPlayer);
                        var storedPower = Spawn("Battery", bx, 21).TryGetComp<CompPowerBattery>();
                        storedPower.parent.SetFaction(Faction.OfPlayer);
                        storedPower.SetStoredEnergyPct(chargedBatteries > 0 ? 1 : 0);
                        bank.Add(storedPower);
                    }
                    map.powerNetManager.UpdatePowerNetsAndConnections_First();
                    power.PowerOn = true;
                    SelfTest.Check(power.PowerNet != null && bank.All(b => b.PowerNet == power.PowerNet),
                        $"catchup: freezer shares a closed net with its {batteries} batteries");
                    var food = Spawn("Meat_Cow", dx, 17);
                    food.stackCount = 13;
                    var foodRot = food.TryGetComp<CompRottable>();
                    foodRot.RotProgress = foodRot.PropsRot.TicksToRotStart - 1;
                    return (food, foodRot, power);
                }
                var freezer = Freezer(0, 4);
                var depletedFreezer = Freezer(10, 0);
                Pawn PlayerAnimal(int dx)
                {
                    var pen = CellRect.CenteredOn(center + new IntVec3(dx, 0, 0), 2);
                    ClearFixture(map, pen); BuildWalls(map, pen, true);
                    foreach (var c in pen) map.terrainGrid.SetTerrain(c, DefDatabase<TerrainDef>.GetNamed("Concrete"));
                    var p = PawnGenerator.GeneratePawn(DefDatabase<PawnKindDef>.GetNamed("Cow"), Faction.OfPlayer);
                    GenSpawn.Spawn(p, pen.CenterCell, map); p.needs.food.CurLevel = p.needs.food.MaxLevel;
                    return p;
                }
                var fedAnimal = PlayerAnimal(13); var hungryAnimal = PlayerAnimal(20);
                float fedFood0 = fedAnimal.needs.food.CurLevel, hungryFood0 = hungryAnimal.needs.food.CurLevel;
                float fedRate = Need_Food.BaseHungerRate(fedAnimal.ageTracker.CurLifeStage, fedAnimal.def);
                float hungryRate = Need_Food.BaseHungerRate(hungryAnimal.ageTracker.CurLifeStage, hungryAnimal.def);
                var hayDef = DefDatabase<ThingDef>.GetNamed("Hay");
                float hayNutrition = hayDef.GetStatValueAbstract(StatDefOf.Nutrition);
                int hay0 = Mathf.CeilToInt((fedRate * 600000 - fedFood0 * .5f) / hayNutrition);
                var hayStacks = new List<Thing>(); int hayRemaining = hay0;
                for (int i = 0; hayRemaining > 0; i++)
                {
                    var hay = ThingMaker.MakeThing(hayDef); hay.stackCount = Math.Min(hayRemaining, hayDef.stackLimit);
                    hayRemaining -= hay.stackCount; hayStacks.Add(GenSpawn.Spawn(hay, fedAnimal.Position + new IntVec3(i % 3 - 1, 0, i / 3 - 1), map));
                }
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                roofed.Position.GetRoom(map).Temperature = -100f;
                var fertility = crops.Select(p => p.GrowthRateFactor_Fertility).ToArray();
                const int elapsed = 10 * 60000;
                SelfTest.Check(crops[0].def.plant.LimitedLifespan && crops[0].Age + elapsed < crops[0].def.plant.LifespanTicks,
                    "catchup: potato lifespan exceeds ten-day fixture gap");

                // A second chunk proves the actual catch-up entry is an exact no-op at zero elapsed.
                var immediateRect = window.SlotRect(x, z + 1);
                var immediate = ChunkSnapshot.Capture(map, immediateRect.Cells);
                immediate.X = GlobalGrid.Mod(x, GlobalGrid.Current.CircumferenceChunks); immediate.Z = z + 1;
                ulong hash = immediate.ContentHash();
                immediate.Unload(map); immediate.Restore(map);
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                CatchUp.Apply(map, immediate, Find.TickManager.TicksGame - immediate.UnloadTick);
                SelfTest.Check(hash == ChunkSnapshot.Capture(map, immediateRect.Cells).ContentHash(), "catchup: zero-elapsed exact round trip");

                // Move the group ahead once so direct east recycles can unload the fixture without the straggler guard.
                var ahead = window.SlotRect(x + 3, z).CenterCell;
                for (int i = 0; i < group.Count; i++) Teleport(group[i], ahead + new IntVec3(i, 0, 0));
                ChunkSnapshot stored = null; int steps = 0;
                while (stored == null && steps < 15)
                {
                    if (!SelfTest.Check(window.Recycle(1, 0) != null, "catchup: forced east recycle")) yield break;
                    yield return () => !Loading.Busy;
                    steps++;
                    stored = ChunkStore.Current.Snapshots.FirstOrDefault(s => s.X == GlobalGrid.Mod(x, GlobalGrid.Current.CircumferenceChunks) && s.Z == z);
                }
                if (!SelfTest.Check(stored != null, "catchup: fixture unloaded into ChunkStore")) yield break;
                stored.UnloadTick -= elapsed;
                int unloadTick = stored.UnloadTick, things = stored.Things.Count;
                double catchupMs = 0;
                for (int i = 0; i < steps; i++)
                {
                    var info = window.Recycle(-1, 0);
                    if (!SelfTest.Check(info != null, "catchup: forced west recycle")) yield break;
                    yield return () => !Loading.Busy;
                    info = window.LastRecycle;
                    catchupMs += info.CatchUpMs;
                }
                SelfTest.Check(Find.TickManager.TicksGame - unloadTick == elapsed, "catchup: paused clock preserves exact ten-day elapsed");
                int tile = GlobalGrid.Current.TileAtChunk(x, z);
                float tempFactor = 0, rotFactor = 0, meanRain = 0, meanSun = 0;
                var snowExpected = (float[])snow0.Clone();
                var noise = new Verse.Noise.Perlin(.03999999910593033, 2, .5, 5,
                    Verse.Gen.HashCombineInt(Verse.Gen.HashCombineInt(stored.X, stored.Z), unloadTick), Verse.Noise.QualityMode.Medium);
                int samples = Math.Min(24, Math.Max(1, elapsed / 60000));
                for (int i = 0; i < samples; i++)
                {
                    int tick = unloadTick + (samples == 1 ? elapsed / 2 : (int)((long)elapsed * i / (samples - 1))) + Find.TickManager.gameStartAbsTick;
                    float temp = GenTemperature.GetTemperatureFromSeasonAtTile(tick, tile);
                    tempFactor += PlantUtility.GrowthRateFactorFor_Temperature(crops[0].def, temp) / samples;
                    rotFactor += GenTemperature.RotRateAtTemperature(temp) / samples;
                    float rainSum = 0, snowSum = 0, weightSum = 0;
                    float days = GenDate.DaysPassedSinceSettle - (Find.TickManager.TicksAbs - tick) / 60000f;
                    var tileInfo = Find.WorldGrid[tile];
                    foreach (var entry in tileInfo.PrimaryBiome.baseWeatherCommonalities)
                    {
                        var w = entry.weather;
                        if (!w.temperatureRange.Includes(temp) || ((int)w.favorability < 2 && days < 8) || w.minMonolithLevel > 0) continue;
                        float weight = entry.commonality * (w.commonalityRainfallFactor?.Evaluate(tileInfo.rainfall) ?? 1);
                        if (weight <= 0) continue;
                        weightSum += weight; rainSum += weight * w.rainRate; snowSum += weight * w.snowRate;
                    }
                    float rain = weightSum > 0 ? rainSum / weightSum : 0, snow = weightSum > 0 ? snowSum / weightSum : 0;
                    meanRain += rain / samples;
                    SelfTest.Info($"catchup: expected weather sample={i} rain={rain:F4} snow={snow:F4}");
                    for (int hour = 0; hour < 24; hour++) meanSun += GenCelestial.CelestialSunGlow(tile, tick - tick % 60000 + hour * 2500) / (24 * samples);
                    float checks = Mathf.CeilToInt(map.Area * .0006f) / (float)map.Area * elapsed / samples;
                    float melt = temp < 0 ? 0 : temp < 10 ? temp * temp * .0058f * .1f : temp * .0058f;
                    for (int n = 0; n < 2; n++)
                        snowExpected[n] = Mathf.Clamp01(snowExpected[n] + checks * ((snow > .001f ? .046f * snow * Mathf.Max(.5f, (noise.GetValue(snowCells[n]) + 1) * .5f) : 0) - melt));
                }
                for (int i = 0; i < crops.Count; i++)
                {
                    float expected = Mathf.Clamp01(.01f + elapsed / (60000f * crops[i].def.plant.growDays) * .55f * fertility[i] * tempFactor);
                    SelfTest.Check(Math.Abs(crops[i].Growth - expected) < .001f && (tempFactor <= 0 || crops[i].Growth > .01f) && expected < .999f,
                        $"catchup: outdoor crop {i} growth={crops[i].Growth:F4} expected={expected:F4} temperatureFactor={tempFactor:F4}");
                }
                SelfTest.Check(Math.Abs(roofed.Growth - .01f) < .001f, "catchup: roofed crop growth unchanged");
                SelfTest.Check(crops.Append(roofed).All(p => p.Age == 2000 + elapsed), "catchup: plant ages advanced by elapsed");
                SelfTest.Check(rotFactor > 0 ? meat.Destroyed : rot.RotProgress == rot0,
                    $"catchup: meat {(rotFactor > 0 ? "rotted away" : "rot progress stayed frozen")} meanRotRate={rotFactor:F4}");
                SelfTest.Check(freezer.power.PowerOn && freezer.meat.Spawned && freezer.rot.Stage == RotStage.Fresh
                    && freezer.rot.RotProgress == rot0 && freezer.meat.Position.GetRoom(map)?.Temperature <= -20,
                    "catchup: powered freezer stays cold and stored meat stays fresh");
                SelfTest.Check(!depletedFreezer.power.PowerOn && (rotFactor > 0 ? depletedFreezer.meat.Destroyed : depletedFreezer.rot.RotProgress == rot0),
                    "catchup: a freezer without enough energy follows ambient spoilage");
                float rate = SteadyEnvironmentEffects.FinalDeteriorationRate(wood) / Mathf.Lerp(1f, 5f, map.weatherManager.RainRate) * Mathf.Lerp(1f, 5f, meanRain);
                int expectedHp = hp0 - Mathf.FloorToInt(rate * elapsed / 60000f);
                SelfTest.Check(!wood.Destroyed && Math.Abs(wood.HitPoints - expectedHp) <= 1, $"catchup: wood HP={wood.HitPoints} expected={expectedHp} rate={rate:F3}");
                float expectedFuel = Math.Max(0, fuel0 - torch.Props.fuelConsumptionRate * 10);
                SelfTest.Check(Math.Abs(torch.Fuel - expectedFuel) < .001f, $"catchup: torch fuel={torch.Fuel:F3} expected={expectedFuel:F3}");
                SelfTest.Check(Math.Abs(battery.StoredEnergy - Math.Max(0, energy0 - 50)) < .001f, $"catchup: battery energy={battery.StoredEnergy:F3} expected={Math.Max(0, energy0 - 50):F3}");
                SelfTest.Check(animal.Spawned && animal.ageTracker.AgeBiologicalTicks == age0 + elapsed, "catchup: deer biological age advanced by elapsed");
                SelfTest.Check(oldPlant.Destroyed || (oldPlantCell.GetPlant(map) is not Plant remainingOld || remainingOld.Age < oldPlantLifespan), "catchup: near-lifespan wild plant died");
                for (int n = 0; n < snowCells.Length; n++)
                    SelfTest.Check(Math.Abs(map.snowGrid.GetDepth(snowCells[n]) - snowExpected[n]) < .01f,
                        $"catchup: snow cell={n} depth={map.snowGrid.GetDepth(snowCells[n]):F4} expected={snowExpected[n]:F4} roofed={n == 2}");
                map.powerNetManager.UpdatePowerNetsAndConnections_First();
                SelfTest.Check(lamp.PowerNet != null && lamp.PowerNet == solar.PowerNet &&
                    lamp.PowerNet.connectors.Count(c => c == lamp) == 1 && lamp.connectParent.connectChildren.Count(c => c == lamp) == 1,
                    "catchup: restored lamp belongs to exactly one transmitter and net");
                float netWatts = -solar.Props.PowerConsumption * meanSun - lamp.Props.PowerConsumption;
                float expectedEnergy = Mathf.Clamp(netWatts * 10 * netBattery.Props.efficiency - 50, 0, netBattery.Props.storedEnergyMax);
                SelfTest.Check(Math.Abs(netBattery.StoredEnergy - expectedEnergy) < 1,
                    $"catchup: closed-net energy={netBattery.StoredEnergy:F3} expected={expectedEnergy:F3} meanSun={meanSun:F4} netWatts={netWatts:F2}");
                int hayLeft = hayStacks.Where(t => t.Spawned).Sum(t => t.stackCount);
                float expectedFood = Math.Max(0, fedFood0 + hay0 * hayNutrition - fedRate * elapsed);
                SelfTest.Check(hayLeft <= 1 && !fedAnimal.Dead && Math.Abs(fedAnimal.needs.food.CurLevel - expectedFood) <= hayNutrition + .001f,
                    $"catchup: fed animal hayConsumed={hay0 - hayLeft} expected={hay0} food={fedAnimal.needs.food.CurLevel:F4} expected={expectedFood:F4}");
                float expectedSeverity = Math.Max(0, elapsed - hungryFood0 / hungryRate) / 150f * .0011325f * Mathf.Lerp(.8f, 1.2f, Rand.ValueSeeded(hungryAnimal.thingIDNumber ^ 0x26EF7A));
                float severity = hungryAnimal.health.hediffSet.GetFirstHediffOfDef(HediffDefOf.Malnutrition)?.Severity ?? 0;
                SelfTest.Check(expectedSeverity >= HediffDefOf.Malnutrition.lethalSeverity ? hungryAnimal.Dead : !hungryAnimal.Dead && Math.Abs(severity - expectedSeverity) < .02f,
                    $"catchup: starving animal dead={hungryAnimal.Dead} severity={severity:F4} expected={expectedSeverity:F4}");
                var returnReport = AwayEvents.Last;
                SelfTest.Check(returnReport != null && returnReport.X == stored.X && returnReport.Z == stored.Z
                    && returnReport.Raids == 0 && returnReport.Deteriorated > 0
                    && returnReport.AnimalDeaths == (hungryAnimal.Dead ? 1 : 0) && returnReport.FoodSpoiled == (rotFactor > 0 ? 33 : 0),
                    "catchup: return report records deterioration, animal deaths and only spoiled food");
                var newPlants = regrowthRect.Cells.Select(c => c.GetPlant(map)).Where(p => p != null).ToList();
                float densityChance = map.wildPlantSpawner.CachedChanceFromDensity;
                float spawnChance = Mathf.Clamp01(densityChance) * Mathf.Clamp01(10000f / (map.Biome.wildPlantRegrowDays * 60000f));
                double expectedSpawns = regrowthRect.Area * (1 - Math.Pow(1 - spawnChance, elapsed * (double)Mathf.CeilToInt(map.Area * .0001f) / map.Area));
                SelfTest.Check(expectedSpawns < 2 || newPlants.Count >= 1, $"catchup: regrowth plants={newPlants.Count} expectedChecksPassing={expectedSpawns:F3}");
                bool LegalPlantCell(Plant p)
                {
                    // CanEverPlantAt rejects the plant itself as a planting blocker.
                    var list = p.Position.GetThingList(map); int index = list.IndexOf(p); list.RemoveAt(index);
                    try { return p.def.CanEverPlantAt(p.Position, map); }
                    finally { list.Insert(index, p); }
                }
                int legalPlants = newPlants.Count(LegalPlantCell);
                SelfTest.Check(legalPlants == newPlants.Count, $"catchup: regrowth legal cells={legalPlants} expected={newPlants.Count}");
                SelfTest.Info($"catchup hash={ChunkSnapshot.Capture(map, rect.Cells).ContentHash():x16}");
                float outdoor = GenTemperature.GetTemperatureFromSeasonAtTile(Find.TickManager.TicksAbs, tile);
                var room = roofed.Position.GetRoom(map);
                SelfTest.Check(room != null && !room.UsesOutdoorTemperature && Math.Abs(room.Temperature - outdoor) < 1,
                    $"catchup: recycled room temperature={room?.Temperature:F2} seasonal outdoor={outdoor:F2}");
                SelfTest.Check(rect.Cells.Where(c => c.Walkable(map)).All(c => map.regionGrid.GetValidRegionAt(c) != null), "catchup: walkable restored cells have valid regions");
                SelfTest.Check(Reach(map, center + new IntVec3(-6, 0, -5), center + new IntVec3(0, 0, -5)), "catchup: restored outdoor path remains reachable");
                SelfTest.Check(!map.fogGrid.IsFogged(center), "catchup: restored fixture remains unfogged");
                for (int i = 0; i < group.Count; i++) Teleport(group[i], positions[i]);
                SelfTest.Info($"perf catchup ms={catchupMs:F2} things={things} gcMB={GC.GetTotalMemory(false) / 1048576}");
                SelfTest.Check(SelfTest.Errors == 0, $"catchup: zero red errors ({SelfTest.Errors})");
            }
            finally { AwayEvents.Enabled = savedAway; }
        }

        static void CheckSlotMeshes(Map map, CellRect slot)
        {
            // Terrain blends and fog also depend on the cells just outside a changed slot.
            var expected = new HashSet<Section>();
            foreach (var c in slot.ExpandedBy(1))
            {
                // The physical seam can coincide with the window's closed wrap edge.
                var origin = new IntVec3(Math.Clamp(c.x, slot.minX, slot.maxX), 0, Math.Clamp(c.z, slot.minZ, slot.maxZ));
                var neighbour = Cylinder.Step(origin, c - origin, map);
                if (neighbour.InBounds(map)) expected.Add(map.mapDrawer.SectionAt(neighbour));
            }
            ulong flags = (ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.FogOfWar | (ulong)MapMeshFlagDefOf.Things;
            foreach (var section in expected) section.dirtyFlags &= ~flags;
            ChunkSnapshot.DirtySections(map, slot);
            int missed = expected.Count(s => (s.dirtyFlags & flags) != flags);
            SelfTest.Check(missed == 0, $"recycle: slot {slot} missed {missed}/{expected.Count} terrain, fog or thing sections");
            foreach (var section in expected) section.dirtyFlags |= flags;
        }

        static HashSet<Section> StripSections(Map map, Window.RecycleInfo info)
        {
            var sections = new HashSet<Section>();
            foreach (var rect in info.Slots)
                for (int x = rect.minX / Section.Size; x <= rect.maxX / Section.Size; x++)
                    for (int z = rect.minZ / Section.Size; z <= rect.maxZ / Section.Size; z++)
                        sections.Add(map.mapDrawer.SectionAt(new IntVec3(x * Section.Size, 0, z * Section.Size)));
            return sections;
        }

        // Replay the same invalidation on already loaded terrain. Time only successful
        // vanilla mesh updates, excluding loading, frame waits and budget deferrals.
        static IEnumerable<Func<bool>> ReplayMeshes(HashSet<Section> sections)
        {
            ulong flags = (ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.FogOfWar | (ulong)MapMeshFlagDefOf.Things;
            double workMs = 0, cleanMs = 0;
            int count = 0;
            foreach (var section in sections)
            {
                if (!WindowMeshes.Available()) yield return WindowMeshes.Available;
                section.dirtyFlags |= flags;
                long start = Stopwatch.GetTimestamp();
                if (section.TryUpdate(section.CellRect)) count++;
                workMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                long clean = Stopwatch.GetTimestamp();
                section.TryUpdate(section.CellRect);
                cleanMs += Stopwatch.GetElapsedTime(clean).TotalMilliseconds;
            }
            SelfTest.Info($"perf meshReplay sections={count} dirtyMs={workMs:F2} cleanMs={cleanMs:F3}");
            SelfTest.Check(count == sections.Count && count > 0, "recycle: every incoming section rebuilt in the mesh replay");
        }

        // Force three recycles onto new ground and three back onto snapshots on each axis.
        public static IEnumerable<Func<bool>> RecyclePerf()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            var map = Find.CurrentMap; var window = map.GetComponent<Window>();
            if (!SelfTest.Check(window.Initialized, "recycle: start window")) yield break;
            window.AutoMove = false;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(window.Size == SelfTest.Size && window.Size == map.Size.x, $"recycle: requested width {SelfTest.Size} loaded as {window.Size}");
            SelfTest.Info($"recycle: biome={map.Biome.defName} thingsPerChunk={map.listerThings.AllThings.Count / (float)(window.Slots * window.Slots):F1}");
            var all = new List<Window.RecycleInfo>();
            int freshReady = 0, freshSections = 0;
            SelfTest.Check(FogFrontier(map) == 0, $"recycle: start window has no fog frontier ({FogFrontier(map)})");
            CheckSlotMeshes(map, window.SlotRect(1, 1));
            CheckSlotMeshes(map, window.SlotRect(0, 0));
            foreach (var (dx, dz) in new[] { (1, 0), (1, 0), (1, 0), (-1, 0), (-1, 0), (-1, 0), (0, 1), (0, 1), (0, 1), (0, -1), (0, -1), (0, -1) })
            {
                Array.Clear(BatchRemoval.PhaseMs, 0, BatchRemoval.PhaseMs.Length); Array.Clear(BatchRemoval.ListMs, 0, 5); Array.Clear(BatchRemoval.ListEntries, 0, 5); BatchRemoval.Passes = 0;
                var elapsed = Stopwatch.StartNew();
                int drawsBefore = WindowCreation.SuspendedDraws;
                var info = window.Recycle(dx, dz);
                if (!SelfTest.Check(info != null, $"recycle: forced dx={dx} dz={dz}")) yield break;
                var frameMs = new List<double>();
                yield return () => { frameMs.Add(Time.unscaledDeltaTime * 1000.0); return !Loading.Busy; };
                double loadedMs = elapsed.Elapsed.TotalMilliseconds;
                // Offscreen sections may already have consumed their flags without updating their layers.
                var sections = StripSections(map, info);
                int pending = sections.Count(WindowMeshes.Dirty);
                if (info.GeneratedCells > 0) { freshReady += sections.Count - pending; freshSections += sections.Count; }
                if (pending > 0)
                    yield return () => { frameMs.Add(Time.unscaledDeltaTime * 1000.0); return !sections.Any(WindowMeshes.Dirty); };
                double readyMs = pending == 0 ? loadedMs : elapsed.Elapsed.TotalMilliseconds;
                frameMs.Sort();
                SelfTest.Info($"perf recycleFrames wallMs={readyMs:F1} dx={dx} dz={dz} loadedMs={loadedMs:F1} pending={pending}/{sections.Count} generated={info.GeneratedCells} frames={frameMs.Count} p50={frameMs[frameMs.Count / 2]:F1} p90={frameMs[frameMs.Count * 9 / 10]:F1} worst={frameMs[^1]:F1} over33={frameMs.Count(f => f > 33.4)}");
                int frontier = FogFrontier(map);
                var neighbours = new Cylinder.Neighbours(map);
                int[] xs = { 0, window.Size - 1, window.EastEdge, (window.EastEdge + 1) % window.Size };
                int[] zs = { 0, window.Size - 1, window.NorthEdge, (window.NorthEdge + 1) % window.Size };
                SelfTest.Check(xs.All(x => zs.All(z => GenAdj.AdjacentCells.All(d =>
                    neighbours.Step(new IntVec3(x, 0, z), d) == Cylinder.Step(new IntVec3(x, 0, z), d, map)))),
                    "recycle: batched neighbours match physical and wrap edges");
                SelfTest.Check(frontier == 0, $"recycle: dx={dx} dz={dz} revealed every walkable cell next to revealed ground (frontier={frontier})");
                SelfTest.Check(WindowCreation.SuspendedDraws > drawsBefore, $"recycle: map drawn while slots loaded ({WindowCreation.SuspendedDraws - drawsBefore} frames)");
                info = window.LastRecycle;
                SelfTest.CheckTiming(info.WorstStepMs <= 351, $"recycle: worst step {info.WorstStepMs:F1} ms <= 351 ms");
                SelfTest.Info($"perf recyclePerf dx={dx} dz={dz} totalMs={info.TotalMs:F0} unloadMs={info.UnloadMs:F0} unloaded={info.Unloaded.Count} listScanMs={BatchRemoval.PhaseMs[0]:F0} despawnMs={BatchRemoval.PhaseMs[1]:F0} passes={BatchRemoval.Passes} listMs(spawned,draw,def,group,haul)={string.Join("/", BatchRemoval.ListMs.Select(v => v.ToString("F0")))} entriesK={string.Join("/", BatchRemoval.ListEntries.Select(v => (v / 1000).ToString()))}");
                all.Add(info);
                if (info.GeneratedCells > 0)
                    foreach (var wait in ReplayMeshes(sections)) yield return wait;
                yield return Frames(5);
            }
            SelfTest.Check(freshReady > 0, $"recycle: {freshReady}/{freshSections} fresh sections ready by load completion");
            int generated = all.Sum(r => r.GeneratedCells), steps = all.Sum(r => r.GenerationSteps);
            const int area = GlobalGrid.ChunkSize * GlobalGrid.ChunkSize;
            const int stepsPerChunk = (area + Loading.CellsPerStep - 1) / Loading.CellsPerStep;
            SelfTest.Check(generated > 0 && generated % area == 0 && steps == generated / area * stepsPerChunk &&
                all.Max(r => r.MaxGenerationCells) <= Loading.CellsPerStep, $"recycle: {generated} cells in {steps} generation steps, max {all.Max(r => r.MaxGenerationCells)}");
            double average = all.Average(r => r.TotalMs);
            SelfTest.Info($"perf recyclePerf meanMs={average:F1} meanUnloadMs={all.Average(r => r.UnloadMs):F1} meanUnloaded={all.Average(r => r.Unloaded.Count):F0} maxMs={all.Max(r => r.TotalMs):F0}");
            SelfTest.Info($"recycle: average recycle work {average:F1} ms, spread over frames");
            var seamRooms = map.regionGrid.AllRooms.Where(r => r.Cells.Any(c => c.x == 0 || c.z == 0 || c.x == map.Size.x - 1 || c.z == map.Size.z - 1)).ToList();
            SelfTest.Check(seamRooms.All(r => r.BorderCells.All(c => c.InBounds(map))), $"recycle: border cells of {seamRooms.Count} seam rooms are wrapped in bounds");
            SelfTest.Check(SelfTest.Errors == 0, $"recycle: zero red errors ({SelfTest.Errors})");
        }
        // Fogged walkable cells beside revealed walkable ground: a reveal that stopped short.
        // Cells across the invisible wrap edge are far apart in the world (unconnected caves meet there).
        static int FogFrontier(Map map, List<IntVec3> examples = null)
        {
            int count = 0; bool torus = Cylinder.On(map);
            foreach (var c in map.AllCells)
            {
                if (!map.fogGrid.IsFogged(c) || !c.Walkable(map) || !FogReveal.CanRevealThrough(map, c)) continue;
                foreach (var d in GenAdj.CardinalDirections)
                {
                    if (torus && Cylinder.CrossesWrapEdge(map, c, d)) continue;
                    var n = torus ? Cylinder.Wrap(c + d) : c + d;
                    if (!FogReveal.CanRevealThrough(map, n) || map.fogGrid.IsFogged(n) || !n.Walkable(map)) continue;
                    count++;
                    if (examples?.Count < 10) examples.Add(c);
                    break;
                }
            }
            return count;
        }
        static void Teleport(Pawn pawn, IntVec3 cell)
        {
            pawn.jobs.StopAll(); pawn.Position = CellFinder.StandableCellNear(cell, pawn.Map, 10); pawn.Notify_Teleported(); pawn.drafter.Drafted = true;
        }
        static List<ulong> LoadedHashes(Map map, List<List<string>> lines = null)
        {
            // Use vanilla's exact eligibility checks, including references from every map,
            // without serializing the compressor grid or altering the map's saved state.
            var original = Find.Maps.ToDictionary(m => m, m => m.compressor);
            try
            {
                foreach (var m in Find.Maps)
                {
                    m.compressor = new MapFileCompressor(m) { compressibilityDecider = new CompressibilityDecider(m) };
                    m.compressor.compressibilityDecider.DetermineReferences();
                }
                var result = new List<ulong>();
                var w = map.GetComponent<Window>();
                foreach (var c in Windows.Addresses(w))
                {
                    var snapshot = ChunkSnapshot.Capture(map, w.SlotRect(c.x, c.z).Cells);
                    // Vanilla load spawns buildings after filth and wipes filth under non-standable ones (GenSpawn.SpawningWipes).
                    snapshot.Things.RemoveAll(t => t is Filth && t.Position.GetThingList(map).Any(b => b is Building && GenSpawn.SpawningWipes(b.def, t.def)));
                    result.Add(snapshot.ContentHash(t => t.IsSaveCompressible()));
                    lines?.Add(snapshot.ContentLines(t => t.IsSaveCompressible())); // the hashed lines, for diffing a mismatch
                }
                return result;
            }
            finally { foreach (var pair in original) pair.Key.compressor = pair.Value; }
        }
        internal static List<string> StoreHashes() => ChunkStore.Current.Snapshots.OrderBy(s => s.X).ThenBy(s => s.Z).Select(s => $"{s.X},{s.Z}:{s.UnloadTick}:{s.ContentHash():X16}").ToList();

        // Synthetic fixtures for seam mode only; the live window never uses this throwaway reset.
        static void ClearFixture(Map map, CellRect rect)
        {
            var things = new HashSet<Thing>();
            // Keep bonded pets too. Despawning one here leaves its owner's saved relation dangling.
            foreach (var c in rect) foreach (var t in c.GetThingList(map))
                if (!Window.PlayerPawn(t) && !(t is Pawn p && p.Faction == Faction.OfPlayer)) things.Add(t);
            using (new SnapshotScope())
                BatchRemoval.Run(map, things, () => { foreach (var t in things) if (t.Spawned) t.DeSpawn(); });
            foreach (var c in rect) ChunkSnapshot.ClearCell(map, c);
            map.fogGrid.Refog(rect);
        }
    }
}
